using System;
using System.IO;
using Unity.Scenes;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ProjectLegion.Gameplay.Benchmarks
{
    public static class GameplayBenchmarkWindowsBuild
    {
        private const string Generated = "Assets/Benchmarks/Gameplay/Generated";
        private const string UnitPrefab = "Assets/Gameplay/Units/Prefabs/RtsUnit.prefab";

        public static void BuildFromCommandLine()
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, "-rts-build-path");
            if (index < 0 || index + 1 >= args.Length ||
                !args[index + 1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
                throw new InvalidOperationException("Select Windows x64 and supply -rts-build-path <file.exe>.");

            int profileIndex = Array.IndexOf(args, "-rts-build-profile");
            string profile = profileIndex < 0 ? "Legacy" :
                profileIndex + 1 < args.Length ? args[profileIndex + 1] : "";
            if (profile != "Legacy" && profile != "Capacity" && profile != "Small" && profile != "Recapture")
                throw new InvalidOperationException("Use -rts-build-profile Legacy|Capacity|Small|Recapture.");
            string[] scenes = profile == "Recapture" ? GenerateRecaptureScenes() : new[] { GenerateScenes(profile) };
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes, locationPathName = args[index + 1],
                target = BuildTarget.StandaloneWindows64, options = BuildOptions.StrictMode
            });
            if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
                throw new InvalidOperationException($"Benchmark build result: {report.summary.result}");
            Debug.Log($"Gameplay benchmark player built: {report.summary.outputPath}; GUID {report.summary.guid}");
        }

        private static string[] GenerateRecaptureScenes()
        {
            string folder = Generated + "/Recapture";
            Directory.CreateDirectory(folder);
            AssetDatabase.Refresh();
            var launcher = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var config = new SerializedObject(new GameObject("Recapture launcher").AddComponent<GameplayBenchmarkRunner>());
            config.FindProperty("_profile").stringValue = "RecaptureLauncher";
            config.ApplyModifiedPropertiesWithoutUndo();
            string path = folder + "/Launch.unity";
            if (!EditorSceneManager.SaveScene(launcher, path)) throw new IOException(path);
            return new[] { path, GenerateScenes("RecaptureRecoverable"), GenerateScenes("RecaptureAllRelevant"),
                GenerateScenes("RecaptureControl") };
        }

        private static string GenerateScenes(string profile)
        {
            bool recapture = profile.StartsWith("Recapture", StringComparison.Ordinal);
            bool capacity = profile is "Capacity" or "Small";
            bool small = profile == "Small";
            string folder = capacity || recapture ? Generated + "/" + profile : Generated;
            string unitPath = folder + "/BenchmarkUnits.unity";
            string mainPath = folder + "/GameplayBenchmark.unity";
            Directory.CreateDirectory(folder);
            AssetDatabase.Refresh();
            var unitScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(UnitPrefab);
            if (prefab == null) throw new InvalidOperationException("RTS unit prefab missing.");
            Vector3[] positions = recapture ? GameplayBenchmarkInput.RecaptureSpawns(profile) : null;
            int groups = recapture ? positions.Length : capacity ? GameplayBenchmarkInput.CapacitySpawnGroups(small) : 1;
            for (int group = 0; group < groups; group++)
            {
                var source = new GameObject($"Benchmark unit spawner {group}").AddComponent<UnitSpawnerAuthoring>();
                var spawn = new SerializedObject(source);
                spawn.FindProperty("_unitPrefab").objectReferenceValue = prefab.GetComponent<UnitAuthoring>();
                spawn.FindProperty("_unitCount").intValue = recapture ? 1 : capacity ? GameplayBenchmarkInput.CapacitySpawnSize(small) : 100;
                spawn.FindProperty("_spacing").floatValue = capacity ? GameplayBenchmarkInput.CapacitySpawnSpacing : .9f;
                spawn.FindProperty("_spawnOrigin").vector3Value = recapture ? positions[group] : capacity
                    ? GameplayBenchmarkInput.CapacitySpawnerOrigin(small, group) : new Vector3(20.55f, 0, 14.55f);
                spawn.ApplyModifiedPropertiesWithoutUndo();
            }
            if (!EditorSceneManager.SaveScene(unitScene, unitPath)) throw new IOException(unitPath);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var subscene = new GameObject("Benchmark baked units").AddComponent<SubScene>();
            subscene.SceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(unitPath);
            subscene.AutoLoadScene = true;

            var camera = new GameObject("Benchmark camera").AddComponent<Camera>();
            camera.gameObject.tag = "MainCamera";
            camera.transform.position = new Vector3(24, 50, -17);
            camera.transform.LookAt(new Vector3(24, 0, 23));
            camera.orthographic = true;
            camera.orthographicSize = 24;
            if (recapture)
            {
                var focus = new Vector3(18, 0, 16.5f);
                camera.transform.position = focus + new Vector3(0, 19, -10);
                camera.transform.LookAt(focus);
                camera.orthographicSize = 7;
            }
            if (capacity)
            {
                Vector3 focus = small ? new Vector3(50, 0, 60) : new Vector3(70, 0, 52);
                camera.transform.position = focus + new Vector3(0, 105, -55);
                camera.transform.LookAt(focus);
                camera.orthographicSize = small ? 32 : 48;
            }
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.13f, .16f, .22f);

            var light = new GameObject("Benchmark light").AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.2f;
            light.transform.rotation = Quaternion.Euler(45, -30, 0);

            Cube("Benchmark floor", capacity ? new Vector3(80, -.1f, 64) : new Vector3(24, -.1f, 24),
                capacity ? new Vector3(160, .2f, 128) : new Vector3(48, .2f, 48),
                GetMaterial(folder, "Floor", new Color(.23f, .27f, .21f)));
            var wall = capacity || recapture ? null : Cube("Benchmark wall", new Vector3(21, .75f, 23.5f), new Vector3(18, 1.5f, 1),
                GetMaterial(folder, "Wall", new Color(.58f, .28f, .12f)));

            var runner = new GameObject("Gameplay benchmark").AddComponent<GameplayBenchmarkRunner>();
            var config = new SerializedObject(runner);
            config.FindProperty("_wall").objectReferenceValue = wall;
            config.FindProperty("_profile").stringValue = profile;
            config.FindProperty("_buildOptions").stringValue = BuildOptions.StrictMode.ToString();
            config.FindProperty("_scriptingBackend").stringValue = PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone).ToString();
            config.ApplyModifiedPropertiesWithoutUndo();
            if (!EditorSceneManager.SaveScene(scene, mainPath)) throw new IOException(mainPath);
            return mainPath;
        }

        private static Material GetMaterial(string folder, string name, Color color)
        {
            string path = folder + "/" + name + ".mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material != null) return material;
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) throw new InvalidOperationException("URP Lit shader unavailable.");
            material = new Material(shader) { color = color };
            AssetDatabase.CreateAsset(material, path);
            return material;
        }

        private static GameObject Cube(string name, Vector3 position, Vector3 scale, Material material)
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = name;
            cube.transform.SetPositionAndRotation(position, Quaternion.identity);
            cube.transform.localScale = scale;
            cube.GetComponent<MeshRenderer>().sharedMaterial = material;
            return cube;
        }
    }
}
