using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace EasyCoop.EditorTools
{
    /// <summary>Keeps the prefab list up to date, puts steam_appid.txt next to test builds, and checks the project.</summary>
    [InitializeOnLoad]
    public sealed class CoopEditor : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        const string ConfigAsset = "Assets/Resources/" + CoopManager.ConfigPath + ".json", PrefabAsset = "Assets/Resources/" + CoopPrefabs.ResourcePath + ".asset";

        static CoopEditor()
        {
            EditorApplication.playModeStateChanged += change => { if (change == PlayModeStateChange.ExitingEditMode && File.Exists(ConfigAsset) && !File.Exists(PrefabAsset)) CollectPrefabs(); };
        }

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            if (!File.Exists(ConfigAsset)) return;
            CollectPrefabs();
            foreach (string problem in Problems()) Debug.LogWarning("[Co-op] " + problem);
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            if (!File.Exists(ConfigAsset)) return;
            CoopConfig config = CoopConfig.Parse(File.ReadAllText(ConfigAsset));
            var target = report.summary.platform;
            bool desktop = target == BuildTarget.StandaloneWindows || target == BuildTarget.StandaloneWindows64 || target == BuildTarget.StandaloneLinux64;
            // Without it Steam only works when it started the game itself. Leave it out of what goes to the store: Steam doesn't need it.
            if (config.Steam && desktop) File.WriteAllText(Path.Combine(Path.GetDirectoryName(report.summary.outputPath), "steam_appid.txt"), config.SteamAppId.ToString());
        }

        /// <summary>Look through every prefab in the project. After that the watcher below keeps the list right as prefabs change.</summary>
        [MenuItem("Easy Co-op/Collect Prefabs")]
        public static void CollectPrefabs()
        {
            var paths = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets("t:Prefab")) paths.Add(AssetDatabase.GUIDToAssetPath(guid));
            Share(paths, true);
        }

        static void Share(IEnumerable<string> paths, bool all)
        {
            var list = AssetDatabase.LoadAssetAtPath<CoopPrefabs>(PrefabAsset);
            if (list == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PrefabAsset));
                list = ScriptableObject.CreateInstance<CoopPrefabs>();
                AssetDatabase.CreateAsset(list, PrefabAsset);
            }
            var now = all ? new List<CoopEntity>() : list.prefabs.FindAll(p => p != null);
            foreach (string path in paths)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab != null && prefab.TryGetComponent<CoopEntity>(out var entity) && !now.Contains(entity)) now.Add(entity);
            }
            var names = new HashSet<string>();
            foreach (var p in now) if (!names.Add(p.name)) Debug.LogError($"[Co-op] Two shared prefabs are named {p.name}. Rename one.", p);
            bool same = list.prefabs.Count == now.Count;
            for (int i = 0; same && i < now.Count; i++) same = list.prefabs[i] == now[i];
            if (same) return;
            list.prefabs = now;
            EditorUtility.SetDirty(list);
            AssetDatabase.SaveAssets();
        }

        sealed class PrefabWatcher : AssetPostprocessor
        {
            static readonly HashSet<string> changed = new HashSet<string>();

            static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (!File.Exists(ConfigAsset)) return;
                bool any = false;
                foreach (var paths in new[] { imported, moved, deleted })
                    foreach (string path in paths) if (path.EndsWith(".prefab")) { changed.Add(path); any = true; }
                if (!any) return;
                EditorApplication.delayCall += () => // assets can't be saved in the middle of an import
                {
                    if (changed.Count == 0) return;
                    var paths = new List<string>(changed);
                    changed.Clear();
                    if (File.Exists(PrefabAsset)) Share(paths, false); else CollectPrefabs();
                };
            }
        }

        [MenuItem("Easy Co-op/Check Project")]
        public static void Check()
        {
            CollectPrefabs();
            var problems = Problems();
            foreach (string p in problems) Debug.LogError("[Co-op] " + p);
            if (problems.Count == 0) Debug.Log("[Co-op] The project is set up.");
        }

        /// <summary>For a batch run: Unity -batchmode -quit -projectPath . -executeMethod EasyCoop.EditorTools.CoopEditor.CheckBatch</summary>
        public static void CheckBatch()
        {
            Check();
            if (Problems().Count > 0) EditorApplication.Exit(1);
        }

        static List<string> Problems()
        {
            var problems = new List<string>();
            if (!File.Exists(ConfigAsset)) { problems.Add("There's no " + ConfigAsset + ". Run tools/coop.py install from the kit."); return problems; }
            CoopConfig config;
            try { config = CoopConfig.Parse(File.ReadAllText(ConfigAsset)); }
            catch (System.FormatException e) { problems.Add(e.Message); return problems; }
            var list = AssetDatabase.LoadAssetAtPath<CoopPrefabs>(PrefabAsset);
            if (config.PlayerPrefab.Length > 0 && (list == null || !list.prefabs.Exists(p => p != null && p.name == config.PlayerPrefab)))
                problems.Add("The config's playerPrefab \"" + config.PlayerPrefab + "\" isn't a prefab with a CoopEntity on it.");
            if (config.Phones && !File.Exists("Assets/StreamingAssets/" + CoopManager.PhoneFolder + "/index.html")) problems.Add("The phone page is missing from StreamingAssets/" + CoopManager.PhoneFolder + ".");
            foreach (string scene in new[] { config.GameScene, config.LobbyScene })
                if (scene.Length > 0 && !System.Array.Exists(EditorBuildSettings.scenes, s => s.enabled && Path.GetFileNameWithoutExtension(s.path) == Path.GetFileNameWithoutExtension(scene)))
                    problems.Add("The scene \"" + scene + "\" isn't in the build settings.");
            if (list != null)
                foreach (var p in list.prefabs)
                    if (p != null && p.animatorParameters.Count > CoopThing.MaxExtras) problems.Add(p.name + " sends more than " + CoopThing.MaxExtras + " animator parameters.");
#if !EASYCOOP_STEAM
            if (config.Steam) problems.Add("Steam is on in the config but the package com.anj.easycoop.steam isn't in the project. Run tools/coop.py install again.");
#endif
            return problems;
        }
    }
}
