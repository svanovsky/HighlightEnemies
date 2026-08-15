using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using UnityEngine;
using UnityEngine.Rendering;

namespace HighlightEnemies;

/// <summary>When an enemy is eligible to be outlined at all.</summary>
public enum HighlightTrigger
{
    /// <summary>Any living enemy in range.</summary>
    Always,

    /// <summary>Only enemies who have recently shot at you, whether they hit or missed.</summary>
    AfterTheyShootAtYou
}

/// <summary>
///     Draws a coloured silhouette outline around enemies, leaving their model and textures completely
///     untouched.
///
///     The technique is an inverted hull: the outline material (from the bundle, see
///     <see cref="OutlineBundle"/>) is appended to each renderer's material list, so Unity draws the
///     mesh a second time, expanded and back-face-only. We never write to a material, a texture, or a
///     property block, so nothing about the character's own rendering changes.
///
///     In outer-boundary mode a second, invisible material is appended alongside it, at a lower render
///     queue, which stamps the character's own pixels into one stencil bit. The hull then rejects those
///     pixels, so interior edges (rig straps, pouches, arms, the weapon) disappear and only the
///     silhouette survives.
///
///     Appending only works for single-submesh meshes. Unity maps material i to submesh i and redraws
///     only the LAST submesh with any extra material, so on a multi-submesh mesh (EFT's chest rigs and
///     glasses frames have two) submesh 0 would get neither the mask nor the hull -- leaving an
///     unmasked hole that neighbouring hulls draw straight across. Those renderers get cloned instead;
///     see <see cref="EnsureClones"/>.
///
///     Occlusion is handled by the depth test inside the shader, per pixel, which is both more accurate
///     and far cheaper than raycasting. The optional line-of-sight check here is a *performance* gate,
///     not the thing that stops this being a wallhack.
/// </summary>
public class EnemyOutliner : MonoBehaviour
{
    /// <summary>Per-enemy tracking: the renderers we outline, and their material arrays as we found them.</summary>
    private sealed class Tracked
    {
        /// <summary>Every renderer we outline, whichever technique it uses.</summary>
        public readonly List<Renderer> Renderers = new();

        /// <summary>Single-submesh renderers, outlined by appending to their material array.</summary>
        public readonly List<Renderer> Appendable = new();

        /// <summary>Multi-submesh renderers, outlined by a cloned renderer per pass.</summary>
        public readonly List<Renderer> Clonable = new();

        /// <summary>
        ///     Renderers we deliberately do NOT outline but must still mask: scope glass, lenses,
        ///     flashlight housings. They are part of the character's visible surface, so leaving them
        ///     unstamped punches a hole in the mask that neighbouring hulls draw straight through.
        /// </summary>
        public readonly List<Renderer> AppendableMaskOnly = new();
        public readonly List<Renderer> ClonableMaskOnly = new();

        /// <summary>Material arrays as we found them, for the appended renderers only.</summary>
        public readonly Dictionary<Renderer, Material[]> Original = new();

        /// <summary>Clone objects, paired with the source renderer so their state can be kept in sync.</summary>
        public readonly List<CloneLink> Clones = new();

        public float RenderersCollectedAt;

        /// <summary>How many renderers PlayerBody reported last time, used to detect gear changes cheaply.</summary>
        public int SourceRendererCount = -1;
    }

    private sealed class CloneLink
    {
        public Renderer Source;
        public Renderer Clone;
        public GameObject Owner;
    }

    /// <summary>
    ///     Sampling head, chest and one leg catches an enemy who is mostly behind cover. Head first,
    ///     because a peeking enemy usually shows their head before anything else.
    /// </summary>
    private static readonly BodyPartType[] LosSamplePoints =
    {
        BodyPartType.head, BodyPartType.body, BodyPartType.leftLeg
    };

    private ManualLogSource _log;

    private readonly Dictionary<Player, Tracked> _active = new();
    private readonly HashSet<Player> _seenThisPass = new();
    private readonly List<Player> _toRemove = new();
    private readonly List<Renderer> _scratch = new();

    private float _nextScan;
    private float _nextDebugLog;

    /// <summary>Which style the attached materials represent, so a live config change re-applies them.</summary>
    private bool _appliedOuterOnly;

    /// <summary>Set so the F9 probe in <see cref="Plugin"/> can report clone state without a lookup.</summary>
    internal static EnemyOutliner Instance { get; private set; }

    public void Init(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    private void LateUpdate()
    {
        if (!Plugin.Enabled.Value || !OutlineBundle.Ready)
        {
            if (_active.Count > 0) ClearAll();
            return;
        }

        if (Time.time < _nextScan)
            return;
        _nextScan = Time.time + Mathf.Max(0.02f, Plugin.ScanInterval.Value);

        try
        {
            Scan();
        }
        catch (Exception ex)
        {
            // Better to switch off mid-raid than to throw once per frame for the next 40 minutes.
            _log.LogError($"Outline scan failed, disabling for this raid: {ex}");
            ClearAll();
            enabled = false;
        }
    }

    private void Scan()
    {
        var gameWorld = Singleton<GameWorld>.Instance;
        var self = gameWorld?.MainPlayer;
        if (gameWorld == null || self == null) { ClearAll(); return; }

        var camera = GetCamera();
        if (camera == null) { ClearAll(); return; }

        var outerOnly = Plugin.OuterBoundaryOnly.Value && OutlineBundle.SupportsOuterOnly;

        OutlineBundle.Apply(Plugin.OutlineColor.Value, Plugin.OutlineWidth.Value,
            Plugin.SeeThroughWalls.Value, outerOnly,
            Plugin.DebugShowMask.Value, Plugin.DebugInvertStencil.Value, Plugin.MaskDilation.Value);

        // Switching style changes WHICH materials are attached, not just their properties, so
        // everything already outlined has to be stripped and re-applied.
        if (outerOnly != _appliedOuterOnly)
        {
            foreach (var pair in _active)
                RemoveOutline(pair.Value);
            _appliedOuterOnly = outerOnly;
        }

        var planes = GeometryUtility.CalculateFrustumPlanes(camera);
        var maxDistanceSqr = Plugin.MaxDistance.Value * Plugin.MaxDistance.Value;
        var limit = Plugin.MaxOutlinedEnemies.Value;
        var requireLos = Plugin.RequireLineOfSight.Value;

        var losOrigin = requireLos ? GetSightOrigin(self) : Vector3.zero;
        var losMask = requireLos ? BuildLosMask() : 0;

        var onlyWhenShotAt = Plugin.Trigger.Value == HighlightTrigger.AfterTheyShootAtYou;
        var shotMemory = Plugin.ShotMemorySeconds.Value;

        _seenThisPass.Clear();
        int alive = 0, inRange = 0, onScreen = 0, unoccluded = 0, shotAtUs = 0;

        var players = gameWorld.AllAlivePlayersList;
        for (var i = 0; i < players.Count; i++)
        {
            var player = players[i];
            if (player == null || player.IsYourPlayer) continue;
            if (player.HealthController == null || !player.HealthController.IsAlive) continue;
            alive++;

            if ((player.Position - self.Position).sqrMagnitude > maxDistanceSqr) continue;
            inRange++;

            // Checked before any renderer work, so enemies who have not engaged you cost almost nothing.
            if (onlyWhenShotAt)
            {
                var since = SecondsSinceShotAtUs(player, self);
                if (since < 0f || since > shotMemory) continue;
                shotAtUs++;
            }

            var state = GetOrCreate(player);
            if (state == null) continue;

            if (!AnyRendererOnScreen(state, planes)) continue;
            onScreen++;

            if (requireLos && !HasLineOfSight(losOrigin, player, losMask)) continue;
            unoccluded++;

            // Already-outlined enemies are never dropped by the cap, so it can't flicker between two
            // enemies competing for the last slot.
            if (_seenThisPass.Count >= limit && !IsOutlined(state)) continue;

            ApplyOutline(state, outerOnly);
            _seenThisPass.Add(player);
        }

        RemoveStale();

        if (Plugin.DebugLogging.Value && Time.time >= _nextDebugLog)
        {
            _nextDebugLog = Time.time + 1f;
            _log.LogInfo($"[dbg] alive={alive} inRange={inRange} " +
                         (onlyWhenShotAt ? $"shotAtUs={shotAtUs} " : "") +
                         $"onScreen={onScreen} " +
                         $"unoccluded={unoccluded} outlined={_seenThisPass.Count} tracked={_active.Count} " +
                         $"los={(requireLos ? "on" : "off (depth test)")} seeThrough={Plugin.SeeThroughWalls.Value} " +
                         $"style={(outerOnly ? "outer-boundary" : "every-piece")} clones={DescribeClones()}");
        }
    }

    // ------------------------------------------------------------------ engagement

    /// <summary>
    ///     Seconds since this enemy last shot at us, or -1 if they never have.
    ///
    ///     Both timestamps come from EFT's own bot bookkeeping rather than anything we track, so they
    ///     survive us not looking at the shooter, and they cost a dictionary lookup:
    ///
    ///     <list type="bullet">
    ///     <item><c>PersonalLastShootTime</c> is stamped by <c>FirearmController.Shot</c> onto the
    ///     bot's current goal enemy, so it fires on every shot aimed at us whether it lands or not.</item>
    ///     <item><c>LastDoHitTime</c> is stamped by <c>BotEnemiesController.HitTarget</c>, which covers
    ///     the case of a bot hitting us while nominally aiming at someone else.</item>
    ///     </list>
    ///
    ///     Both are <see cref="Time.time"/>, the same clock used here.
    /// </summary>
    private static float SecondsSinceShotAtUs(Player enemy, Player self)
    {
        BotOwner botOwner;
        try
        {
            botOwner = enemy.AIData?.BotOwner;
        }
        catch
        {
            return -1f;
        }

        // No BotOwner means not AI. In SPT there are no live opponents, so this is just a safety net.
        var infos = botOwner?.EnemiesController?.EnemyInfos;
        if (infos == null) return -1f;

        if (!infos.TryGetValue(self, out var info) || info == null)
        {
            // The dictionary is keyed by IPlayer and the key is normally the very same object, but fall
            // back to matching on profile id rather than silently reporting "never shot at us".
            info = null;
            foreach (var pair in infos)
            {
                if (pair.Key == null || pair.Value == null) continue;
                if (pair.Key.ProfileId != self.ProfileId) continue;
                info = pair.Value;
                break;
            }

            if (info == null) return -1f;
        }

        var last = Mathf.Max(info.PersonalLastShootTime, info.LastDoHitTime);
        if (last <= 0f) return -1f;

        return Time.time - last;
    }

    // ------------------------------------------------------------------ visibility

    private static Vector3 GetSightOrigin(Player self)
    {
        // The HEAD BONE, deliberately not the camera. With a third-person camera mod running the camera
        // sits several metres behind the character, so camera-origin rays pass through your own body and
        // through the wall you are standing against.
        if (self.MainParts != null && self.MainParts.TryGetValue(BodyPartType.head, out var head) && head != null)
            return head.Position;

        return self.Position + Vector3.up * 1.5f;
    }

    private static int BuildLosMask()
    {
        // World geometry ONLY. This mask contains no player layers at all, which is why the old
        // self-occlusion bug (every enemy blocked by their own collider) cannot happen here -- there is
        // nothing to exclude and no special-casing needed.
        int mask = LayersMaskController.HighPolyWithTerrainMask;

        if (Plugin.FoliageBlocksSight.Value)
            mask |= LayersMaskController.Foliage;

        return mask;
    }

    private static bool HasLineOfSight(Vector3 origin, Player target, int mask)
    {
        var parts = target.MainParts;
        if (parts == null)
            return true;   // can't tell -- assume visible rather than silently dropping the enemy

        for (var i = 0; i < LosSamplePoints.Length; i++)
        {
            if (!parts.TryGetValue(LosSamplePoints[i], out var part) || part == null)
                continue;

            if (!Physics.Linecast(origin, part.Position, mask, QueryTriggerInteraction.Ignore))
                return true;   // early exit on the first clear sightline
        }

        return false;
    }

    private static bool AnyRendererOnScreen(Tracked state, Plane[] planes)
    {
        var renderers = state.Renderers;
        for (var i = 0; i < renderers.Count; i++)
        {
            var renderer = renderers[i];
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
            if (GeometryUtility.TestPlanesAABB(planes, renderer.bounds)) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ applying the outline

    private Tracked GetOrCreate(Player player)
    {
        if (!_active.TryGetValue(player, out var state))
        {
            state = new Tracked();
            _active[player] = state;
        }

        // Gear changes swap renderers in and out, so the list goes stale.
        if (state.Renderers.Count == 0 || Time.time - state.RenderersCollectedAt > 5f)
        {
            state.RenderersCollectedAt = Time.time;

            // Rebuilding tears down and recreates every clone, so only do it when the renderer set has
            // actually changed. A plain count comparison catches gear changes and costs nothing.
            if (state.Renderers.Count == 0 || CountSourceRenderers(player) != state.SourceRendererCount)
            {
                // Drop the outline first -- otherwise renderers we stop tracking keep our material forever.
                RemoveOutline(state);
                CollectRenderers(player, state);
            }
        }

        return state.Renderers.Count > 0 ? state : null;
    }

    /// <summary>Raw renderer count straight from PlayerBody, before any filtering.</summary>
    private int CountSourceRenderers(Player player)
    {
        _scratch.Clear();
        try
        {
            player.PlayerBody?.GetRenderersNonAlloc(_scratch);
        }
        catch
        {
            return -1;   // force a rebuild rather than trusting a stale list
        }
        return _scratch.Count;
    }

    private void CollectRenderers(Player player, Tracked state)
    {
        state.Renderers.Clear();
        state.Appendable.Clear();
        state.Clonable.Clear();
        state.AppendableMaskOnly.Clear();
        state.ClonableMaskOnly.Clear();

        _scratch.Clear();
        try
        {
            player.PlayerBody?.GetRenderersNonAlloc(_scratch);
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Could not collect renderers for a player: {ex.Message}");
            return;
        }

        state.SourceRendererCount = _scratch.Count;

        for (var i = 0; i < _scratch.Count; i++)
        {
            var renderer = _scratch[i];
            if (!ShouldMask(renderer)) continue;

            state.Renderers.Add(renderer);

            var outline = ShouldOutline(renderer);

            // One submesh means an appended material covers the whole mesh, which is the cheap path.
            // More than one and appending would only ever reach the last submesh.
            if (SubMeshCount(renderer) > 1)
            {
                if (outline) state.Clonable.Add(renderer);
                else state.ClonableMaskOnly.Add(renderer);
            }
            else
            {
                if (outline) state.Appendable.Add(renderer);
                else state.AppendableMaskOnly.Add(renderer);
            }
        }
    }

    private static int SubMeshCount(Renderer renderer)
    {
        var mesh = GetMesh(renderer);
        return mesh != null ? mesh.subMeshCount : 1;
    }

    private static Mesh GetMesh(Renderer renderer)
    {
        if (renderer is SkinnedMeshRenderer skinned)
            return skinned.sharedMesh;

        var filter = renderer.GetComponent<MeshFilter>();
        return filter != null ? filter.sharedMesh : null;
    }

    /// <summary>
    ///     Which renderers get stamped into the mask.
    ///
    ///     Deliberately broader than <see cref="ShouldOutline"/>: masking and outlining are different
    ///     questions. Anything that is part of the character's visible surface must be stamped, even
    ///     when we would never draw a hull around it, because an unstamped area is a hole that every
    ///     neighbouring hull draws straight through.
    /// </summary>
    private static bool ShouldMask(Renderer renderer) => MaskRejectionReason(renderer) == null;

    /// <summary>
    ///     Null when the renderer should be masked, otherwise why it was rejected.
    ///
    ///     Returning the reason rather than a bare bool is what lets the F9 probe say *why* a piece of
    ///     gear is unmasked. An unmasked area is a hole every neighbouring hull draws through, so
    ///     "which renderer, and why" is the only question worth asking when interior edges appear.
    /// </summary>
    internal static string MaskRejectionReason(Renderer renderer)
    {
        if (renderer == null) return "null";

        // Only real geometry. Appending a material to a ParticleSystemRenderer / TrailRenderer does
        // something quite different and quite wrong.
        if (!(renderer is SkinnedMeshRenderer || renderer is MeshRenderer))
            return "not a mesh renderer (" + renderer.GetType().Name + ")";

        var materials = renderer.sharedMaterials;
        if (materials == null || materials.Length == 0)
            return "no materials";

        // 'shadow' is EFT's shadow-caster proxy: a separate, coarser mesh. Stamping it would push the
        // mask out past the real silhouette and eat the outline; outlining it would draw a second
        // silhouette beside the character. Excluded from both.
        for (var i = 0; i < materials.Length; i++)
        {
            var material = materials[i];
            if (material?.shader != null && material.shader.name == "shadow")
                return "carries a 'shadow' material (slot " + i + " of " + materials.Length + ")";
        }

        return null;
    }

    /// <summary>Which renderers are worth drawing a hull around.</summary>
    internal static bool ShouldOutline(Renderer renderer)
    {
        if (!Plugin.SkipTransparentParts.Value) return true;

        // Lenses, visors, scope glass, flashlight housings. Unity's Transparent queue starts at 3000.
        // They sit inside the silhouette, so a hull around them is invisible at best and a smear at
        // worst -- but they are still masked, which is the part that used to be missing.
        var materials = renderer.sharedMaterials;
        for (var i = 0; i < materials.Length; i++)
        {
            var material = materials[i];
            if (material == null) continue;
            if (ReferenceEquals(material, OutlineBundle.Outline)) continue;
            if (ReferenceEquals(material, OutlineBundle.Mask)) continue;
            if (material.renderQueue >= 3000) return false;
        }

        return true;
    }

    private static bool IsOutlined(Tracked state) => state.Original.Count > 0 || state.Clones.Count > 0;

    private void ApplyOutline(Tracked state, bool outerOnly)
    {
        var outline = OutlineBundle.Outline;
        if (outline == null) return;

        var mask = outerOnly ? OutlineBundle.Mask : null;

        AppendToSingleSubmeshRenderers(state, state.Appendable, outline, mask);

        // Mask-only renderers contribute nothing when the stencil is not in use.
        if (mask != null)
            AppendToSingleSubmeshRenderers(state, state.AppendableMaskOnly, null, mask);

        EnsureClones(state, outline, mask);
        SyncClones(state, true);
    }

    private static void AppendToSingleSubmeshRenderers(Tracked state, List<Renderer> renderers,
        Material outline, Material mask)
    {
        var extraCount = (mask != null ? 1 : 0) + (outline != null ? 1 : 0);
        if (extraCount == 0) return;

        for (var i = 0; i < renderers.Count; i++)
        {
            var renderer = renderers[i];
            if (renderer == null || state.Original.ContainsKey(renderer)) continue;

            // sharedMaterials, NOT materials. Reading .materials clones every material on the renderer,
            // and a fully geared character has 30+ renderers -- a serious memory and perf trap.
            var original = renderer.sharedMaterials;
            if (original == null) continue;

            var extended = new Material[original.Length + extraCount];
            Array.Copy(original, extended, original.Length);

            // Array order is irrelevant to draw order -- the render queue on each material decides
            // that, which is precisely why the mask (Transparent+50) is guaranteed to run before the
            // hull (Transparent+100) across every renderer and every enemy.
            var slot = original.Length;
            if (mask != null) extended[slot++] = mask;
            if (outline != null) extended[slot] = outline;

            // One submesh, so the extra materials redraw the whole mesh. That redraw, through the
            // inverted-hull shader, is the outline.
            renderer.sharedMaterials = extended;
            state.Original[renderer] = original;
        }
    }

    /// <summary>
    ///     Builds the clone renderers used for multi-submesh meshes.
    ///
    ///     A clone shares the source mesh and (for skinned meshes) its bones, so Unity poses it
    ///     identically for free, and carries one copy of our material PER SUBMESH -- which is the whole
    ///     point, since that reaches every submesh instead of only the last. The source renderer is
    ///     never touched.
    ///
    ///     Mask and hull need separate clones: a single clone cannot host both, because material index
    ///     maps to submesh index, and putting both passes in one material would break the global
    ///     ordering that makes the stencil work.
    /// </summary>
    private void EnsureClones(Tracked state, Material outline, Material mask)
    {
        if (state.Clones.Count > 0)
            return;
        if (state.Clonable.Count == 0 && (mask == null || state.ClonableMaskOnly.Count == 0))
            return;

        for (var i = 0; i < state.Clonable.Count; i++)
        {
            var source = state.Clonable[i];
            if (source == null) continue;

            var submeshes = SubMeshCount(source);

            // Mask first only for readability; the render queue decides the actual draw order.
            if (mask != null)
                AddClone(state, source, mask, submeshes, "HE_Mask");

            AddClone(state, source, outline, submeshes, "HE_Outline");
        }

        if (mask == null) return;

        for (var i = 0; i < state.ClonableMaskOnly.Count; i++)
        {
            var source = state.ClonableMaskOnly[i];
            if (source == null) continue;

            AddClone(state, source, mask, SubMeshCount(source), "HE_Mask");
        }
    }

    private void AddClone(Tracked state, Renderer source, Material material, int submeshes, string name)
    {
        try
        {
            var owner = new GameObject(name);
            owner.transform.SetParent(source.transform, false);
            owner.layer = source.gameObject.layer;

            var materials = new Material[submeshes];
            for (var i = 0; i < submeshes; i++)
                materials[i] = material;

            Renderer clone;

            if (source is SkinnedMeshRenderer skinned)
            {
                var skinnedClone = owner.AddComponent<SkinnedMeshRenderer>();
                skinnedClone.sharedMesh = skinned.sharedMesh;
                // Sharing the bone array is what makes the clone follow the animation without any
                // per-frame work on our side.
                skinnedClone.bones = skinned.bones;
                skinnedClone.rootBone = skinned.rootBone;
                skinnedClone.localBounds = skinned.localBounds;
                // Recompute bounds every frame rather than trusting the copied localBounds. It costs a
                // little, but a clone that gets frustum-culled by stale bounds is invisible while still
                // reporting enabled -- a failure that looks exactly like the shader not working.
                skinnedClone.updateWhenOffscreen = true;
                skinnedClone.quality = skinned.quality;
                clone = skinnedClone;
            }
            else
            {
                var mesh = GetMesh(source);
                if (mesh == null) { Destroy(owner); return; }

                owner.AddComponent<MeshFilter>().sharedMesh = mesh;
                clone = owner.AddComponent<MeshRenderer>();
            }

            clone.sharedMaterials = materials;
            clone.shadowCastingMode = ShadowCastingMode.Off;
            clone.receiveShadows = false;
            clone.lightProbeUsage = LightProbeUsage.Off;
            clone.reflectionProbeUsage = ReflectionProbeUsage.Off;
            clone.enabled = false;

            state.Clones.Add(new CloneLink { Source = source, Clone = clone, Owner = owner });
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Could not clone a renderer for the outline: {ex.Message}");
        }
    }

    /// <summary>
    ///     Matches each clone's enabled state to its source. This matters for LOD groups: EFT keeps
    ///     LOD0 and LOD1 renderers side by side and toggles between them, so a clone left permanently
    ///     on would draw the hidden LOD's outline as well.
    /// </summary>
    private static void SyncClones(Tracked state, bool visible)
    {
        for (var i = 0; i < state.Clones.Count; i++)
        {
            var link = state.Clones[i];
            if (link.Clone == null) continue;

            link.Clone.enabled = visible
                                 && link.Source != null
                                 && link.Source.enabled
                                 && link.Source.gameObject.activeInHierarchy;
        }
    }

    private static void DestroyClones(Tracked state)
    {
        for (var i = 0; i < state.Clones.Count; i++)
        {
            var owner = state.Clones[i].Owner;
            if (owner != null)
                Destroy(owner);
        }
        state.Clones.Clear();
    }

    /// <summary>Stops drawing the outline, but keeps the clones around for reuse.</summary>
    private static void HideOutline(Tracked state)
    {
        if (state.Original.Count > 0)
        {
            foreach (var pair in state.Original)
                RestoreRenderer(pair.Key, pair.Value);

            state.Original.Clear();
        }

        SyncClones(state, false);
    }

    /// <summary>Hides the outline and tears the clones down too.</summary>
    private static void RemoveOutline(Tracked state)
    {
        HideOutline(state);
        DestroyClones(state);
    }

    private static bool IsOurs(Material material) =>
        material != null &&
        (ReferenceEquals(material, OutlineBundle.Outline) || ReferenceEquals(material, OutlineBundle.Mask));

    private static void RestoreRenderer(Renderer renderer, Material[] original)
    {
        if (renderer == null) return;

        var current = renderer.sharedMaterials;

        // Strip our materials off the end of whatever is there NOW, rather than blindly reinstating the
        // array we cached. The game reassigns gear materials at runtime, and restoring a stale cache
        // would silently undo its change. Counting from the end also copes with a style switch, where
        // one style attaches two materials and the other attaches one.
        if (current != null)
        {
            var ours = 0;
            while (ours < current.Length && IsOurs(current[current.Length - 1 - ours]))
                ours++;

            if (ours > 0)
            {
                var trimmed = new Material[current.Length - ours];
                Array.Copy(current, trimmed, trimmed.Length);
                renderer.sharedMaterials = trimmed;
                return;
            }
        }

        // Our materials are not where we left them -- something else rewrote the array. The cached one
        // is still closer to correct than leaving a stray outline attached.
        if (original != null)
            renderer.sharedMaterials = original;
    }

    private void RemoveStale()
    {
        if (_active.Count == 0) return;

        _toRemove.Clear();

        foreach (var pair in _active)
        {
            var player = pair.Key;
            var state = pair.Value;

            var gone = player == null
                       || player.HealthController == null
                       || !player.HealthController.IsAlive;

            if (gone)
            {
                RemoveOutline(state);
                _toRemove.Add(player);
                continue;
            }

            // Hide rather than remove: the enemy is still tracked, so keeping the clones avoids
            // rebuilding them every time someone steps in and out of view.
            if (!_seenThisPass.Contains(player))
                HideOutline(state);
        }

        for (var i = 0; i < _toRemove.Count; i++)
            _active.Remove(_toRemove[i]);
    }

    /// <summary>
    ///     "created/enabled/rendering" across every tracked enemy.
    ///
    ///     Created but not enabled means the source renderer is switched off (an inactive LOD, usually).
    ///     Enabled but not rendering means the clone exists and is on yet its GameObject is inactive,
    ///     which is the failure to look for if masked gear still shows interior edges.
    /// </summary>
    internal static string DescribeClones()
    {
        if (Instance == null) return "no outliner";

        int created = 0, enabled = 0, rendering = 0;

        foreach (var pair in Instance._active)
        {
            var clones = pair.Value.Clones;
            for (var i = 0; i < clones.Count; i++)
            {
                created++;
                var clone = clones[i].Clone;
                if (clone == null) continue;
                if (clone.enabled) enabled++;
                if (clone.enabled && clone.gameObject.activeInHierarchy) rendering++;
            }
        }

        return $"{created}/{enabled}/{rendering}";
    }

    // ------------------------------------------------------------------ shared

    private static Camera GetCamera()
    {
        try
        {
            var managed = CameraManager.Instance;
            if (managed != null && managed.Camera != null)
                return managed.Camera;
        }
        catch
        {
            // CameraManager is not available outside a raid.
        }
        return Camera.main;
    }

    public void ClearAll()
    {
        foreach (var pair in _active)
            RemoveOutline(pair.Value);

        _active.Clear();
        _seenThisPass.Clear();
    }

    private void OnDestroy()
    {
        ClearAll();
        if (ReferenceEquals(Instance, this))
            Instance = null;
    }
}
