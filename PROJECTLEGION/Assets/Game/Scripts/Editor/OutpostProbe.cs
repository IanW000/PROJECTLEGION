using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

internal static class OutpostProbe
{
    private const string ScenePath = "Assets/Game/Scenes/FrontierOutpost.unity";

    [MenuItem("PROJECTLEGION/Frontier Outpost/Build Windows Development")]
    internal static void Build()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer)
            throw new InvalidOperationException("Exit Play Mode and wait for any active build.");

        string folder = Path.GetFullPath("../.utmp/Frontier-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(folder);
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.Development,
            locationPathName = Path.Combine(folder, "FrontierOutpost.exe")
        });
        var summary = report.summary;
        string result = $"{summary.result}, {summary.totalErrors} errors, {summary.totalWarnings} warnings, {summary.totalTime} at {folder}";
        File.WriteAllText(Path.Combine(folder, "BuildSummary.txt"), result);
        Debug.Log(result);
        if (summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException(result);
    }
}