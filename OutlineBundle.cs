using System;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace HighlightEnemies;

/// <summary>
///     Loads the custom shaders out of the AssetBundle built by the Unity project in <c>unity/</c>, and
///     owns the shared <see cref="Material"/> instances made from them.
///
///     A bundle is unavoidable: <c>Shader.Find</c> can only return shaders the game itself compiled,
///     and EFT ships nothing usable for a silhouette outline (HANDOFF.md section 4).
/// </summary>
internal static class OutlineBundle
{
    private const string BundleFileName = "highlightenemies.bundle";
    private const string OutlineShaderName = "HighlightEnemies/EnemyOutline";
    private const string MaskShaderName = "HighlightEnemies/EnemyMask";

    private static readonly int OutlineColorId = Shader.PropertyToID("_OutlineColor");
    private static readonly int OutlineWidthId = Shader.PropertyToID("_OutlineWidth");
    private static readonly int ZTestModeId = Shader.PropertyToID("_ZTestMode");
    private static readonly int StencilCompId = Shader.PropertyToID("_StencilComp");
    private static readonly int ColorWriteId = Shader.PropertyToID("_ColorWrite");
    private static readonly int MaskDilateId = Shader.PropertyToID("_MaskDilate");

    private static AssetBundle _bundle;

    /// <summary>The inverted hull. Null until <see cref="Load"/> succeeds; the mod stays inert while it is.</summary>
    public static Material Outline { get; private set; }

    /// <summary>
    ///     Stencil-only pass that stamps the character's own pixels so the hull can skip them.
    ///     Null if the bundle predates the mask shader, in which case only per-piece mode is available.
    /// </summary>
    public static Material Mask { get; private set; }

    /// <summary>Human-readable reason the bundle could not be used, for the log and the F9 probe.</summary>
    public static string FailureReason { get; private set; }

    public static bool Ready => Outline != null;

    /// <summary>False when the bundle is too old to contain <c>EnemyMask.shader</c>.</summary>
    public static bool SupportsOuterOnly => Mask != null;

    public static bool Load(ManualLogSource log)
    {
        if (Ready)
            return true;

        var directory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        if (string.IsNullOrEmpty(directory))
        {
            Fail(log, "Could not determine the plugin's own directory.");
            return false;
        }

        var path = Path.Combine(directory, BundleFileName);
        if (!File.Exists(path))
        {
            Fail(log,
                $"No shader bundle at {path}. Build it with the Unity project in the mod's unity/ folder " +
                "(HighlightEnemies -> Build Asset Bundle) and drop it next to the DLL.");
            return false;
        }

        try
        {
            _bundle = AssetBundle.LoadFromFile(path);
        }
        catch (Exception ex)
        {
            Fail(log, $"AssetBundle.LoadFromFile threw for {path}: {ex.Message}");
            return false;
        }

        if (_bundle == null)
        {
            Fail(log,
                $"AssetBundle.LoadFromFile returned null for {path}. The usual cause is a bundle built " +
                "for the wrong platform or a badly mismatched Unity version -- it must be " +
                "StandaloneWindows64 from Unity 2022.3.x.");
            return false;
        }

        var shaders = _bundle.LoadAllAssets<Shader>().Where(s => s != null).ToArray();
        if (shaders.Length == 0)
        {
            Fail(log, $"The bundle at {path} contains no Shader asset.");
            Unload();
            return false;
        }

        var outlineShader = shaders.FirstOrDefault(s => s.name == OutlineShaderName);
        if (outlineShader == null)
        {
            Fail(log, $"The bundle contains no '{OutlineShaderName}'. Found: {string.Join(", ", shaders.Select(s => s.name))}");
            Unload();
            return false;
        }

        // A shader that failed to compile for this platform still loads as an object; isSupported is
        // what actually tells you it will render. Without this check the mod looks like it works and
        // silently draws nothing (or magenta).
        if (!outlineShader.isSupported)
        {
            Fail(log, $"Shader '{outlineShader.name}' loaded but reports isSupported=false -- it did not compile for this GPU/platform.");
            Unload();
            return false;
        }

        Outline = new Material(outlineShader)
        {
            name = "HighlightEnemies_Outline",
            // Stops Unity destroying it on scene changes (raid transitions) and keeps it out of saves.
            hideFlags = HideFlags.HideAndDontSave
        };

        var maskShader = shaders.FirstOrDefault(s => s.name == MaskShaderName);
        if (maskShader != null && maskShader.isSupported)
        {
            Mask = new Material(maskShader)
            {
                name = "HighlightEnemies_Mask",
                hideFlags = HideFlags.HideAndDontSave
            };
        }
        else
        {
            // Not fatal. Per-piece mode needs only the outline shader, so degrade to that rather than
            // disabling the mod entirely.
            log.LogWarning($"'{MaskShaderName}' missing or unsupported -- outer-boundary mode is unavailable, " +
                           "falling back to outlining every piece. Rebuild the bundle to get it.");
        }

        FailureReason = null;
        log.LogInfo($"Outline shader loaded from bundle: {outlineShader.name}" +
                    (Mask != null ? " (+ stencil mask)" : " (no stencil mask)"));
        return true;
    }

    /// <summary>Pushes the current config onto the shared materials. Cheap; safe to call every scan.</summary>
    public static void Apply(Color colour, float widthPixels, bool seeThroughWalls, bool outerBoundaryOnly,
        bool showMask = false, bool invertStencil = false, float maskDilate = 1f)
    {
        if (Outline == null)
            return;

        var zTest = (float)(seeThroughWalls ? CompareFunction.Always : CompareFunction.LessEqual);

        Outline.SetColor(OutlineColorId, colour);
        Outline.SetFloat(OutlineWidthId, widthPixels);
        Outline.SetFloat(ZTestModeId, zTest);

        // NotEqual = draw only where the mask did NOT stamp, i.e. the outer boundary.
        // Equal    = the diagnostic inverse (see below).
        // Always   = ignore the stencil entirely, so every renderer keeps its own outline.
        CompareFunction comparison;
        if (!outerBoundaryOnly || Mask == null)
            comparison = CompareFunction.Always;
        else if (invertStencil)
            // Diagnostic. If stencil works at all, Equal draws the hull ONLY where the mask stamped,
            // filling the enemy solid. If the stencil write is a no-op, the buffer reads 0, Equal is
            // never satisfied, and NOTHING draws. Solid enemy vs no outline is an unambiguous answer to
            // "is the stencil buffer actually working here", which no amount of staring can give.
            comparison = CompareFunction.Equal;
        else
            comparison = CompareFunction.NotEqual;

        Outline.SetFloat(StencilCompId, (float)comparison);

        // The mask must use the same depth test as the outline. If the outline draws through walls but
        // the mask does not, nothing gets stamped behind a wall, every hull pixel passes the stencil
        // test, and the enemy renders as a solid filled shape instead of an edge.
        if (Mask != null)
        {
            Mask.SetFloat(ZTestModeId, zTest);

            // Diagnostic: 15 makes the stencil coverage visible, 0 is the normal invisible pass.
            Mask.SetFloat(ColorWriteId, showMask ? 15f : 0f);
            Mask.SetFloat(MaskDilateId, maskDilate);
        }
    }

    private static void Fail(ManualLogSource log, string reason)
    {
        FailureReason = reason;
        // Logged once at startup rather than per frame -- a raid-long error spam is worse than useless.
        log.LogWarning($"Outline disabled. {reason}");
    }

    private static void Unload()
    {
        if (_bundle == null)
            return;

        _bundle.Unload(true);
        _bundle = null;
    }
}
