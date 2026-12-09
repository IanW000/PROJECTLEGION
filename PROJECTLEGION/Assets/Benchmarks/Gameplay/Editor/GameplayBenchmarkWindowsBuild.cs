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
        private const string UnitScene = Generated + "/BenchmarkUnits.unity";
        private const string MainScene = Generated + "/GameplayBenchmark.unity";

        public static void BuildFromCommandLine()
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, "-rts-build-path");
            if (index < 0 || index + 1 >= args.Length ||
                !args[index + 1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
                throw new InvalidOperationException("Select Windows x64 and supply -rts-build-path <file.exe>.");

            GenerateScenes();
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { MainScene }, locationPathName = args[index + 1],
                target = BuildTarget.StandaloneWindows64, options = BuildOptions.StrictMode
            });
            if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
                throw new InvalidOperationException($"Benchmark build result: {report.summary.result}");
            Debug.Log($"Gameplay benchmark player built: {report.summary.outputPath}");
        }

        private static void GenerateScenes()
        {
            Directory.CreateDirectory(Generated);
            AssetDatabase.Refresh();
            var unitScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var source = new GameObject("Benchmark unit spawner").AddComponent<UnitSpawnerAuthoring>();
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(UnitPrefab);
            if (prefab == null) throw new InvalidOperationException("RTS unit prefab missing.");
            var spawn = new SerializedObject(source);
            spawn.FindProperty("_unitPrefab").objectReferenceValue = prefab.GetComponent<UnitAuthoring>();
            spawn.FindProperty("_unitCount").intValue = 100;
            spawn.FindProperty("_spacing").floatValue = .9f;
            spawn.FindProperty("_spawnOrigin").vector3Value = new Vector3(20.55f, 0, 14.55f);
            spawn.ApplyModifiedPropertiesWithoutUndo();
            if (!EditorSceneManager.SaveScene(unitScene, UnitScene)) throw new IOException(UnitScene);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var subscene = new GameObject("Benchmark baked units").AddComponent<SubScene>();
            subscene.SceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(UnitScene);
            subscene.AutoLoadScene = true;

            var camera = new GameObject("Benchmark camera").AddComponent<Camera>();
            camera.gameObject.tag = "MainCamera";
            camera.transform.position = new Vector3(24, 50, -17);
            camera.transform.LookAt(new Vector3(24, 0, 23));
            camera.orthographic = true;
            camera.orthographicSize = 24;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.13f, .16f, .22f);

            var light = new GameObject("Benchmark light").AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.2f;
            light.transform.rotation = Quaternion.Euler(45, -30, 0);

            Cube("Benchmark floor", new Vector3(24, -.1f, 24), new Vector3(48, .2f, 48),
                GetMaterial("Floor", new Color(.23f, .27f, .21f)));
            var wall = Cube("Benchmark wall", new Vector3(21, .75f, 23.5f), new Vector3(18, 1.5f, 1),
                GetMaterial("Wall", new Color(.58f, .28f, .12f)));

            var runner = new GameObject("Gameplay benchmark").AddComponent<GameplayBenchmarkRunner>();
            var config = new SerializedObject(runner);
            config.FindProperty("_wall").objectReferenceValue = wall;
            config.FindProperty("_buildOptions").stringValue = BuildOptions.StrictMode.ToString();
            config.FindProperty("_scriptingBackend").stringValue = PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone).ToString();
            config.ApplyModifiedPropertiesWithoutUndo();
            if (!EditorSceneManager.SaveScene(scene, MainScene)) throw new IOException(MainScene);
        }

        private static Material GetMaterial(string name, Color color)
        {
            string path = Generated + "/" + name + ".mat";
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
