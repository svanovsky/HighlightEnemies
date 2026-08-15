using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using UnityEngine;

namespace HighlightEnemies;

/// <summary>
///     Draws a coloured silhouette outline around enemies you can actually see.
///
///     The outline is a custom inverted-hull shader shipped in an AssetBundle (built by the Unity
///     project under unity/). The character's own model, textures and materials are never modified.
///
///     F9 dumps a shader/renderer report for the nearest enemy, which is the tool to reach for when
///     something renders wrongly.
/// </summary>
// Forge requires: GUID "com.username.modname", and a plugin name of "Username-ModName" using
// only letters, numbers and a single dash. The GUID here must match the one entered on the
// mod page when uploading.
[BepInPlugin("com.svanovsky.highlightenemies", "Svanovsky-HighlightEnemies", "1.0.0")]
public class Plugin : BaseUnityPlugin
{
    internal static ConfigEntry<bool> Enabled;
    internal static ConfigEntry<HighlightTrigger> Trigger;
    internal static ConfigEntry<float> ShotMemorySeconds;
    internal static ConfigEntry<Color> OutlineColor;
    internal static ConfigEntry<float> OutlineWidth;
    internal static ConfigEntry<bool> OuterBoundaryOnly;
    internal static ConfigEntry<bool> SeeThroughWalls;
    internal static ConfigEntry<bool> SkipTransparentParts;
    internal static ConfigEntry<float> MaskDilation;
    internal static ConfigEntry<float> MaxDistance;
    internal static ConfigEntry<int> MaxOutlinedEnemies;
    internal static ConfigEntry<float> ScanInterval;
    internal static ConfigEntry<bool> RequireLineOfSight;
    internal static ConfigEntry<bool> FoliageBlocksSight;
    internal static ConfigEntry<bool> DebugLogging;
    internal static ConfigEntry<bool> DebugShowMask;
    internal static ConfigEntry<bool> DebugInvertStencil;
    private ConfigEntry<KeyboardShortcut> _probeKey;

    private EnemyOutliner _outliner;
    private bool _bundleChecked;

    private void Awake()
    {
        Enabled = Config.Bind("General", "Enabled", true,
            "Turns the whole mod on or off.");

        Trigger = Config.Bind("General", "Highlight which enemies", HighlightTrigger.Always,
            "Always - every enemy in range gets an outline.\n\n" +
            "AfterTheyShootAtYou - enemies stay completely unmarked until they actually shoot at you. " +
            "A near miss counts, so you find out who is shooting the moment the first round comes your " +
            "way. Much quieter than Always, and it will not tell you about anyone who has not engaged you.");

        ShotMemorySeconds = Config.Bind("General", "Keep them marked for (seconds)", 8f,
            new ConfigDescription(
                "How long an enemy keeps their outline after their last shot at you.\n\n" +
                "Low (2-5) makes it a muzzle-flash flicker. High (30+) keeps anyone who has engaged you " +
                "marked for the rest of the fight. Only matters when 'Highlight which enemies' is set to " +
                "AfterTheyShootAtYou.",
                new AcceptableValueRange<float>(1f, 120f)));

        MaxDistance = Config.Bind("General", "Maximum distance (metres)", 300f,
            new ConfigDescription("Enemies further away than this are ignored completely.",
                new AcceptableValueRange<float>(10f, 1000f)));

        OutlineColor = Config.Bind("Appearance", "Outline colour", Color.red,
            "The colour of the outline. Red by default.");

        OutlineWidth = Config.Bind("Appearance", "Outline thickness", 2.5f,
            new ConfigDescription(
                "How thick the outline is, measured in screen pixels, so it looks the same whether the " +
                "enemy is right in front of you or far away.\n\n" +
                "Around 2-3 is comfortable. Above 5, distant enemies turn into solid coloured blobs.",
                new AcceptableValueRange<float>(0.5f, 12f)));

        OuterBoundaryOnly = Config.Bind("Appearance", "Single clean outline (BETA)", true,
            "*** BETA - THIS DOES NOT WORK PERFECTLY YET ***\n\n" +
            "ON - tries to draw one clean outline around the whole enemy, like Valorant. It works well " +
            "on most enemies, but on some gear (chest rigs especially) you may still see faint lines " +
            "inside the outline. If that happens, try raising 'Seam cleanup' below, or just turn this off.\n\n" +
            "OFF - outlines every piece separately, so the rig, pouches, backpack, arms and weapon each " +
            "get their own edge. Busier looking, but completely reliable and it makes gear easy to read. " +
            "Use this if the beta option misbehaves.");

        MaskDilation = Config.Bind("Appearance", "Seam cleanup", 1f,
            new ConfigDescription(
                "Helps the BETA single-outline option above hide the faint lines that can appear where " +
                "two pieces of gear meet.\n\n" +
                "Raise it a little if you still see lines inside the outline. Lower it toward 0 if the " +
                "outline itself starts looking thin or eaten away. Does nothing unless the BETA option is on.",
                new AcceptableValueRange<float>(0f, 4f)));

        SeeThroughWalls = Config.Bind("Appearance", "See enemies through walls", false,
            "OFF - the outline is hidden by anything in front of the enemy, exactly like the enemy " +
            "themselves. Peek round a corner and you see only the part that is actually exposed. This is " +
            "how the mod is meant to be played.\n\n" +
            "ON - draws outlines straight through walls. This is a wallhack. It is here for testing and " +
            "for anyone who wants it, but it is a very different game.");

        SkipTransparentParts = Config.Bind("Appearance", "Leave glass alone", true,
            "Keeps outlines off glasses, visors and scope lenses. Leave this on - turning it off tends " +
            "to smear colour across the enemy's face.");

        ScanInterval = Config.Bind("Performance", "Update rate (seconds)", 0.1f,
            new ConfigDescription(
                "How often the mod re-checks which enemies should be outlined. The outline itself is drawn " +
                "every frame regardless, so this only changes how quickly enemies are picked up. The " +
                "default is ten times a second, which is smooth and cheap.",
                new AcceptableValueRange<float>(0.02f, 1f)));

        MaxOutlinedEnemies = Config.Bind("Performance", "Maximum enemies outlined at once", 12,
            new ConfigDescription(
                "A safety limit for very busy fights. Enemies already outlined are never dropped to make " +
                "room, so the outlines will not flicker between targets.",
                new AcceptableValueRange<int>(1, 32)));

        RequireLineOfSight = Config.Bind("Performance", "Extra visibility check", false,
            "Leave this OFF unless you are chasing frames.\n\n" +
            "The mod already hides outlines behind walls properly without it. This adds an extra check " +
            "that saves a little CPU in crowded fights, but it can occasionally miss an enemy whose " +
            "shoulder is the only thing showing.");

        FoliageBlocksSight = Config.Bind("Performance", "Bushes block the extra check", false,
            "Only used when 'Extra visibility check' is on. Counts bushes and grass as blocking.");

        DebugLogging = Config.Bind("Debug", "Log diagnostics", false,
            "Writes a line to the BepInEx log once a second showing how many enemies passed each stage. " +
            "Turn this on first if outlines are not appearing - it says exactly where they are being lost.");

        DebugShowMask = Config.Bind("Debug", "Show internal mask", false,
            "Developer diagnostic. Paints enemies bright green to show which parts the BETA single-outline " +
            "option is able to cover. Anything left untinted is a part it cannot handle yet.");

        DebugInvertStencil = Config.Bind("Debug", "Invert internal mask test", false,
            "Developer diagnostic, only useful when reporting a bug with the BETA single-outline option. " +
            "Leave it off.");

        _probeKey = Config.Bind("Debug", "Diagnostic report key", new KeyboardShortcut(KeyCode.F9),
            "Press this in a raid, near an enemy, to write shader-probe.txt next to the mod's DLL. " +
            "Attach that file if you report a problem - it describes exactly what the mod sees.");

        Logger.LogInfo("HighlightEnemies loaded.");
    }

    private void Update()
    {
        // Deferred to the first frame rather than done in Awake: BepInEx plugins load before Unity's
        // graphics device is fully up, and loading an AssetBundle that early can return null.
        if (!_bundleChecked)
        {
            _bundleChecked = true;
            OutlineBundle.Load(Logger);
        }

        EnsureOutliner();

        if (_probeKey.Value.IsDown())
        {
            try { DumpNearestEnemy(); }
            catch (Exception ex) { Logger.LogError($"Probe failed: {ex}"); }
        }
    }

    private void EnsureOutliner()
    {
        if (_outliner != null) return;
        if (!OutlineBundle.Ready) return;

        var gameWorld = Singleton<GameWorld>.Instance;
        if (gameWorld == null || gameWorld.MainPlayer == null) return;

        _outliner = gameWorld.gameObject.AddComponent<EnemyOutliner>();
        _outliner.Init(Logger);
        Logger.LogInfo("Enemy outliner attached for this raid.");
    }

    // ------------------------------------------------------------------ probe

    private void DumpNearestEnemy()
    {
        var report = new StringBuilder();
        report.AppendLine("=== HighlightEnemies probe ===");
        report.AppendLine($"time            : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        report.AppendLine($"outline bundle  : {(OutlineBundle.Ready ? "LOADED" : "NOT LOADED")}");
        if (!OutlineBundle.Ready)
            report.AppendLine($"  reason        : {OutlineBundle.FailureReason ?? "(not attempted yet)"}");
        report.AppendLine($"stencil mask    : {(OutlineBundle.SupportsOuterOnly ? "available" : "MISSING (outer-boundary mode unavailable)")}");
        report.AppendLine($"style requested : {(Plugin.OuterBoundaryOnly.Value ? "outer boundary" : "every piece")}");
        report.AppendLine($"clone objects   : {EnemyOutliner.DescribeClones()}");
        report.AppendLine();

        var gameWorld = Singleton<GameWorld>.Instance;
        if (gameWorld == null || gameWorld.MainPlayer == null)
        {
            report.AppendLine("Not in a raid -- no enemy data.");
            WriteReport(report.ToString());
            return;
        }

        var me = gameWorld.MainPlayer;
        var candidates = gameWorld.AllAlivePlayersList
            .Where(p => p != null && !p.IsYourPlayer && p.HealthController != null && p.HealthController.IsAlive)
            .OrderBy(p => Vector3.Distance(p.Position, me.Position))
            .ToList();

        if (candidates.Count == 0)
        {
            report.AppendLine("No living enemies found nearby.");
            WriteReport(report.ToString());
            return;
        }

        var target = candidates[0];
        report.AppendLine($"alive enemies   : {candidates.Count}");
        report.AppendLine($"nearest         : {Describe(target)}  ({Vector3.Distance(target.Position, me.Position):F1} m)");
        report.AppendLine();

        var renderers = new List<Renderer>();
        try
        {
            target.PlayerBody?.GetRenderersNonAlloc(renderers);
        }
        catch (Exception ex)
        {
            report.AppendLine($"GetRenderersNonAlloc failed: {ex.Message}");
        }
        report.AppendLine($"renderers found : {renderers.Count}");
        report.AppendLine();

        AppendRendererTable(report, renderers);
        AppendShaderDetail(report, renderers);

        WriteReport(report.ToString());
    }

    /// <summary>
    ///     Per-renderer submesh counts and which outlining path each one takes.
    ///
    ///     This is the table that matters. Unity maps material i to submesh i and redraws only the LAST
    ///     submesh with any extra material, so appending covers a single-submesh mesh completely but
    ///     leaves submesh 0 of a multi-submesh mesh untouched -- unmasked, so neighbouring hulls draw
    ///     straight across it. Those renderers are cloned instead. A "clone" count above zero is
    ///     expected and healthy; it is how EFT's chest rigs and glasses frames are handled.
    /// </summary>
    private static void AppendRendererTable(StringBuilder report, List<Renderer> renderers)
    {
        report.AppendLine("--- renderers ---");
        report.AppendLine("  NOTE: 'mats' includes any of ours currently attached (mask and/or outline).");
        report.AppendLine("  path: append = mask+hull via material list | CLONE = via cloned renderer");
        report.AppendLine("        mask-only = stamped but deliberately not outlined (glass, lenses)");
        report.AppendLine("        UNMASKED = a hole in the mask; neighbouring hulls draw through it");
        report.AppendLine();
        report.AppendLine("  sub  mats  path       object / shaders");

        int appendPath = 0, clonePath = 0, maskOnly = 0, unmasked = 0;
        var unmaskedDetail = new List<string>();

        foreach (var renderer in renderers)
        {
            if (renderer == null) continue;

            var mesh = GetMesh(renderer);
            var submeshes = mesh != null ? mesh.subMeshCount : -1;
            var materials = renderer.sharedMaterials;
            var materialCount = materials?.Length ?? 0;

            var reason = EnemyOutliner.MaskRejectionReason(renderer);

            string path;
            if (reason != null)
            {
                path = "UNMASKED";
                unmasked++;
                unmaskedDetail.Add($"    [{renderer.name}] -- {reason}");
            }
            else if (!EnemyOutliner.ShouldOutline(renderer))
            {
                path = submeshes > 1 ? "mask-only*" : "mask-only";
                maskOnly++;
            }
            else if (submeshes > 1)
            {
                path = "CLONE";
                clonePath++;
            }
            else
            {
                path = "append";
                appendPath++;
            }

            report.AppendLine($"  {submeshes,3}  {materialCount,4}  {path,-10} [{renderer.name}]");
            report.AppendLine($"                       {DescribeShaders(materials)}");
        }

        report.AppendLine();
        report.AppendLine($"  append     : {appendPath}");
        report.AppendLine($"  CLONE      : {clonePath}   (each needs 2 clone objects: mask + hull)");
        report.AppendLine($"  mask-only  : {maskOnly}   (* = also cloned)");
        report.AppendLine($"  UNMASKED   : {unmasked}   <-- these are the holes; anything here that is");
        report.AppendLine( "               visible body or gear is a bug, not a deliberate skip");
        foreach (var line in unmaskedDetail)
            report.AppendLine(line);
        report.AppendLine();
    }

    /// <summary>Every distinct shader on the renderer, with its queue. Ours are marked.</summary>
    private static string DescribeShaders(Material[] materials)
    {
        if (materials == null || materials.Length == 0) return "(no materials)";

        var seen = new List<string>();
        foreach (var material in materials)
        {
            if (material == null || material.shader == null) continue;

            var mine = ReferenceEquals(material, OutlineBundle.Outline) ||
                       ReferenceEquals(material, OutlineBundle.Mask);
            var entry = $"{material.shader.name}({material.renderQueue}){(mine ? "*OURS" : "")}";
            if (!seen.Contains(entry)) seen.Add(entry);
        }

        return seen.Count > 0 ? string.Join("  ", seen) : "(no shaders)";
    }

    /// <summary>
    ///     True if the renderer carries a genuinely transparent material.
    ///
    ///     Our own mask and outline materials sit at queue 3050/3100, so they must be excluded --
    ///     otherwise every renderer we have already outlined reads back as "transparent, skipped",
    ///     which is exactly backwards and hides what the table is meant to show.
    /// </summary>
    private static bool IsTransparent(Material[] materials)
    {
        if (materials == null) return false;
        foreach (var material in materials)
        {
            if (material == null) continue;
            if (ReferenceEquals(material, OutlineBundle.Outline)) continue;
            if (ReferenceEquals(material, OutlineBundle.Mask)) continue;
            if (material.renderQueue >= 3000) return true;
        }
        return false;
    }

    private static Mesh GetMesh(Renderer renderer)
    {
        if (renderer is SkinnedMeshRenderer skinned)
            return skinned.sharedMesh;

        var filter = renderer.GetComponent<MeshFilter>();
        return filter != null ? filter.sharedMesh : null;
    }

    private static void AppendShaderDetail(StringBuilder report, List<Renderer> renderers)
    {
        var byShader = new Dictionary<string, ShaderInfo>();
        foreach (var renderer in renderers)
        {
            if (renderer == null) continue;
            var mats = renderer.sharedMaterials;   // NOT .materials -- that would clone every material
            if (mats == null) continue;

            foreach (var mat in mats)
            {
                if (mat == null || mat.shader == null) continue;
                var key = mat.shader.name;
                if (!byShader.TryGetValue(key, out var info))
                {
                    info = new ShaderInfo { Shader = mat.shader, ExampleMaterial = mat.name, RenderQueue = mat.renderQueue };
                    byShader[key] = info;
                }
                info.Count++;
            }
        }

        report.AppendLine($"distinct shaders: {byShader.Count}");
        report.AppendLine();

        foreach (var kvp in byShader.OrderByDescending(k => k.Value.Count))
        {
            report.AppendLine("--------------------------------------------------------------");
            report.AppendLine($"SHADER   : {kvp.Key}");
            report.AppendLine($"used by  : {kvp.Value.Count} material slot(s), e.g. \"{kvp.Value.ExampleMaterial}\"");
            report.AppendLine($"queue    : {kvp.Value.RenderQueue}");
            AppendProperties(report, kvp.Value.Shader);
            AppendKeywords(report, kvp.Value.Shader);
            report.AppendLine();
        }
    }

    private static void AppendProperties(StringBuilder report, Shader shader)
    {
        try
        {
            var count = shader.GetPropertyCount();
            report.AppendLine($"properties ({count}):");

            var notable = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var name = shader.GetPropertyName(i);
                var type = shader.GetPropertyType(i);
                var lower = name.ToLowerInvariant();
                var isNotable = lower.Contains("color") || lower.Contains("emis") || lower.Contains("rim") ||
                                lower.Contains("outline") || lower.Contains("glow") || lower.Contains("fresnel") ||
                                lower.Contains("tint") || lower.Contains("highlight");
                var line = $"      [{type}] {name}";
                if (isNotable) notable.Add(line); else report.AppendLine(line);
            }

            if (notable.Count > 0)
            {
                report.AppendLine("  >>> NOTABLE:");
                foreach (var line in notable) report.AppendLine("  *" + line);
            }
        }
        catch (Exception ex)
        {
            report.AppendLine($"  (property enumeration failed: {ex.Message})");
        }
    }

    private static void AppendKeywords(StringBuilder report, Shader shader)
    {
        try
        {
            var names = shader.keywordSpace.keywordNames;
            report.AppendLine($"keywords ({names.Length}):");
            foreach (var k in names)
            {
                var lower = k.ToLowerInvariant();
                var isNotable = lower.Contains("outline") || lower.Contains("emis") || lower.Contains("rim") ||
                                lower.Contains("glow") || lower.Contains("highlight");
                report.AppendLine($"    {(isNotable ? "*" : " ")} {k}");
            }
        }
        catch (Exception ex)
        {
            report.AppendLine($"  (keyword enumeration failed: {ex.Message})");
        }
    }

    private static string Describe(Player p)
    {
        var kind = p.IsAI ? "AI" : "player";
        var nickname = "?";
        try { nickname = p.Profile?.Info?.Nickname ?? "?"; } catch { }
        return $"{nickname} [{kind}, side={p.Side}]";
    }

    private void WriteReport(string text)
    {
        Logger.LogInfo(text);
        try
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
            var path = Path.Combine(dir, "shader-probe.txt");
            File.WriteAllText(path, text);
            Logger.LogInfo($"Probe report written to: {path}");
        }
        catch (Exception ex)
        {
            Logger.LogError($"Could not write probe file: {ex.Message}");
        }
    }

    private class ShaderInfo
    {
        public Shader Shader;
        public string ExampleMaterial;
        public int RenderQueue;
        public int Count;
    }
}
