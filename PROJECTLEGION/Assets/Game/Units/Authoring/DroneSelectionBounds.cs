using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using UnityEngine;

namespace ProjectLegion.Game
{
    // Entities Graphics bakes the two material slots onto separate render entities.
    // Keep the logical unit pickable by the existing WorldRenderBounds query.
    [RequireComponent(typeof(MeshFilter))]
    public sealed class DroneSelectionBounds : MonoBehaviour
    {
        private sealed class BoundsBaker : Baker<DroneSelectionBounds>
        {
            public override void Bake(DroneSelectionBounds authoring)
            {
                var mesh = GetComponent<MeshFilter>().sharedMesh;
                DependsOn(mesh);
                var entity = GetEntity(TransformUsageFlags.Dynamic);
                AddComponent(entity, new RenderBounds
                {
                    Value = new AABB { Center = mesh.bounds.center, Extents = mesh.bounds.extents }
                });
                AddComponent<WorldRenderBounds>(entity);
                AddComponent<ProjectLegion.Gameplay.SquadNavigation>(entity);
            }
        }
    }
}