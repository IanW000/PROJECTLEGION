using System;
using System.Linq;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Rendering;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

internal static class FrontierCheck
{
    [MenuItem("PROJECTLEGION/Frontier Outpost/Check running squad")]
    private static void Check()
    {
        var scene = SceneManager.GetActiveScene();
        if (!Application.isPlaying || scene.name != "FrontierOutpost")
            throw new InvalidOperationException("Run FrontierOutpost and wait for BattlefieldUnits to load.");

        var manager = World.DefaultGameObjectInjectionWorld.EntityManager;
        using var units = manager.CreateEntityQuery(typeof(UnitTag));
        using var pickable = manager.CreateEntityQuery(typeof(UnitTag), typeof(WorldRenderBounds));
        using var selected = manager.CreateEntityQuery(typeof(UnitTag), typeof(UnitSelected));
        int count = units.CalculateEntityCount();
        int bounds = pickable.CalculateEntityCount();
        if (count != 12 || bounds != count)
            throw new InvalidOperationException($"Expected 12 drones with picking bounds. Found {count} units and {bounds} bounds.");

        foreach (var renderer in scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<MeshRenderer>(true)))
        {
            if (!renderer.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh ||
                renderer.sharedMaterials.Any(m => !m || !m.shader.isSupported || m.shader.name == "Hidden/InternalErrorShader"))
                throw new InvalidOperationException($"Check mesh or material on {renderer.name}.");
        }
        Debug.Log($"Frontier Outpost has {count} pickable drones, {selected.CalculateEntityCount()} selected.");
    }
}