using System.IO;
using UnityEditor;
using UnityEngine;

namespace HighlightEnemies.EditorTools
{
    /// <summary>
    ///     Packs EnemyOutline.shader into an AssetBundle the BepInEx plugin can load at runtime.
    ///
    ///     A bundle is the only reliable way to ship a custom shader into EFT: Shader.Find can only
    ///     return shaders the game already compiled, and nothing resembling an outline shader is
    ///     present (checked -- see HANDOFF.md section 4).
    /// </summary>
    public static class BuildAssetBundle
    {
        private const string BundleName = "highlightenemies.bundle";

        /// <summary>Every shader under here is packed into the bundle.</summary>
        private const string ShaderFolder = "Assets/HighlightEnemies";

        /// <summary>Relative to the Unity project root (the folder containing Assets/).</summary>
        private const string OutputFolder = "Build";

        /// <summary>Where the plugin expects to find the bundle. Empty string disables the copy.</summary>
        private const string DeployFolder = @"C:\Games\SPT\BepInEx\plugins\HighlightEnemies";

        // Ctrl+Shift+H. Deliberately not %#b -- that is Unity's own Build Settings shortcut.
        [MenuItem("HighlightEnemies/Build Asset Bundle %#h")]
        public static void Build()
        {
            var shaderGuids = AssetDatabase.FindAssets("t:Shader", new[] { ShaderFolder });
            if (shaderGuids.Length == 0)
            {
                Debug.LogError($"[HighlightEnemies] No shaders found under {ShaderFolder}. Nothing to build.");
                return;
            }

            foreach (var guid in shaderGuids)
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);

                // Assign the bundle name in code rather than relying on the .meta file, so a fresh
                // clone of the project builds correctly without anyone setting it in the inspector.
                var importer = AssetImporter.GetAtPath(path);
                if (importer == null)
                {
                    Debug.LogError($"[HighlightEnemies] No importer for {path}.");
                    return;
                }

                if (importer.assetBundleName != BundleName)
                {
                    importer.assetBundleName = BundleName;
                    importer.SaveAndReimport();
                }

                Debug.Log($"[HighlightEnemies] Packing {path}");
            }

            Directory.CreateDirectory(OutputFolder);

            var manifest = BuildPipeline.BuildAssetBundles(
                OutputFolder,
                // ForceRebuild because a cached bundle will happily ignore an edited shader.
                // ChunkBasedCompression keeps load time low; the bundle is tiny either way.
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[HighlightEnemies] BuildAssetBundles returned null -- check the console for shader compile errors.");
                return;
            }

            var built = Path.Combine(OutputFolder, BundleName);
            if (!File.Exists(built))
            {
                Debug.LogError($"[HighlightEnemies] Expected {built} but it was not produced.");
                return;
            }

            var size = new FileInfo(built).Length;
            Debug.Log($"[HighlightEnemies] Built {built} ({size:N0} bytes).");

            Deploy(built);
            AssetDatabase.Refresh();
        }

        private static void Deploy(string builtBundle)
        {
            if (string.IsNullOrEmpty(DeployFolder))
                return;

            try
            {
                Directory.CreateDirectory(DeployFolder);
                var destination = Path.Combine(DeployFolder, BundleName);
                File.Copy(builtBundle, destination, true);
                Debug.Log($"[HighlightEnemies] Copied to {destination}. Restart the game to pick it up.");
            }
            catch (IOException ex)
            {
                // Most likely the game is running and holding the file open. Not fatal -- the bundle in
                // Build/ is still good, it just needs copying by hand.
                Debug.LogWarning($"[HighlightEnemies] Built OK but could not copy to {DeployFolder}: {ex.Message}");
            }
        }

        [MenuItem("HighlightEnemies/Reveal Build Folder")]
        public static void Reveal()
        {
            Directory.CreateDirectory(OutputFolder);
            EditorUtility.RevealInFinder(Path.GetFullPath(OutputFolder));
        }
    }
}
