using System.Collections.Generic;
using Unity.Entities;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    // The GameObject controller invokes this system on the main thread after updating the camera.
    [DisableAutoCreation]
    internal partial class UnitSelectionSystem : SystemBase
    {
        private EntityQuery _selected;

        protected override void OnCreate() =>
            _selected = GetEntityQuery(ComponentType.ReadOnly<UnitTag>(), ComponentType.ReadWrite<UnitSelected>());

        protected override void OnUpdate() { }

        // Inspection never enables UnitSelected, which is the command authority.
        private readonly List<Entity> _inspected = new(8);
        internal IReadOnlyList<Entity> Inspection
        {
            get
            {
                for (int i = _inspected.Count - 1; i >= 0; --i)
                    if (!EntityManager.HasComponent<Combatant>(_inspected[i]) ||
                        !EntityManager.GetComponentData<Combatant>(_inspected[i]).Hostile)
                        _inspected.RemoveAt(i);
                return _inspected;
            }
        }

        internal void Clear()
        {
            _inspected.Clear();
            EntityManager.SetComponentEnabled<UnitSelected>(_selected, false);
        }

        internal void SelectSingle(Ray ray, float maxDistance, bool toggle)
        {
            var nearest = Pick(ray, maxDistance);
            if (nearest != Entity.Null && EntityManager.HasComponent<Combatant>(nearest) &&
                EntityManager.GetComponentData<Combatant>(nearest).Hostile)
            {
                if (toggle) return;
                Clear();
                _inspected.Add(nearest);
                return;
            }
            _inspected.Clear();
            if (!toggle || nearest == Entity.Null) Clear();
            if (nearest != Entity.Null)
                EntityManager.SetComponentEnabled<UnitSelected>(nearest,
                    !toggle || !EntityManager.IsComponentEnabled<UnitSelected>(nearest));
        }

        internal Entity Pick(Ray ray, float maxDistance)
        {
            Entity nearest = Entity.Null;
            float nearestDistance = maxDistance;
            ulong nearestId = ulong.MaxValue;
            foreach (var (renderBounds, id, entity) in SystemAPI
                         .Query<RefRO<WorldRenderBounds>, RefRO<UnitId>>()
                         .WithAll<UnitTag>()
                         .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState).WithEntityAccess())
            {
                if (!EntityManager.HasComponent<UnitSelected>(entity) &&
                    !EntityManager.HasComponent<Combatant>(entity)) continue;
                var aabb = renderBounds.ValueRO.Value;
                var bounds = new Bounds(aabb.Center, aabb.Size);
                if (EntityManager.HasComponent<Combatant>(entity) && EntityManager.GetComponentData<Combatant>(entity).Melee)
                    bounds = new Bounds((Vector3)EntityManager.GetComponentData<LocalTransform>(entity).Position +
                        Vector3.up*.9f, new Vector3(.92f,1.8f,.92f));
                if (EntityManager.HasComponent<Combatant>(entity) && EntityManager.GetComponentData<Combatant>(entity).Tank)
                    bounds = new Bounds((Vector3)EntityManager.GetComponentData<LocalTransform>(entity).Position +
                        Vector3.up*.32f, new Vector3(.92f,.64f,.92f));
                if (EntityManager.HasComponent<TitanWalker>(entity))
                    bounds = new Bounds((Vector3)EntityManager.GetComponentData<LocalTransform>(entity).Position +
                        Vector3.up*1.38f,new Vector3(2.18f,2.76f,1.9f));
                if (EntityManager.HasComponent<GunshipFlight>(entity))
                    bounds = new Bounds(EntityManager.GetComponentData<LocalTransform>(entity).Position,new Vector3(1.72f,1,2.2f));
                if (!bounds.IntersectRay(ray, out float distance) || distance > nearestDistance ||
                    (distance == nearestDistance && id.ValueRO.Value >= nearestId))
                    continue;

                nearest = entity;
                nearestDistance = distance;
                nearestId = id.ValueRO.Value;
            }

            if (nearest != Entity.Null && EntityManager.HasComponent<Combatant>(nearest) &&
                EntityManager.GetComponentData<Combatant>(nearest).Hostile &&
                !World.GetExistingSystemManaged<DroneCombatSystem>().Clear(ray.origin,ray.GetPoint(nearestDistance)))
                return Entity.Null;
            return nearest;
        }

        internal void SelectBox(Camera camera, Rect screenRect, bool additive)
        {
            if (!additive) Clear();
            else _inspected.Clear();

            Rect viewport = camera.pixelRect;
            Vector2 minimum = (screenRect.min - viewport.min) * 2f / viewport.size - Vector2.one;
            Vector2 maximum = (screenRect.max - viewport.min) * 2f / viewport.size - Vector2.one;
            Matrix4x4 view = camera.worldToCameraMatrix;
            Matrix4x4 viewProjection = camera.projectionMatrix * view;
            float near = camera.nearClipPlane;
            float far = camera.farClipPlane;
            bool Inside(Vector3 position)
            {
                float depth = -view.MultiplyPoint3x4(position).z;
                if (depth < near || depth > far) return false;
                Vector4 clip = viewProjection * new Vector4(position.x, position.y, position.z, 1f);
                return clip.w > 0f && clip.x >= minimum.x * clip.w && clip.x <= maximum.x * clip.w &&
                    clip.y >= minimum.y * clip.w && clip.y <= maximum.y * clip.w;
            }

            foreach (var (transform, selected) in SystemAPI
                         .Query<RefRO<LocalToWorld>, EnabledRefRW<UnitSelected>>().WithAll<UnitTag>()
                         .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState))
            {
                if (Inside(transform.ValueRO.Position)) selected.ValueRW = true;
            }

            if (!_selected.IsEmpty) return;
            foreach (var (transform, combat, entity) in SystemAPI
                         .Query<RefRO<LocalToWorld>, RefRO<Combatant>>().WithAll<UnitTag>().WithEntityAccess())
                if (combat.ValueRO.Hostile && Inside(transform.ValueRO.Position))
                    _inspected.Add(entity);
        }

        internal void CollectIndicatorMatrices(List<Matrix4x4> matrices, float radius, float height)
        {
            matrices.Clear();
            var scale = new Vector3(radius, radius, radius);
            foreach (var transform in SystemAPI.Query<RefRO<LocalToWorld>>().WithAll<UnitTag, UnitSelected>())
            {
                Vector3 position = transform.ValueRO.Position;
                position.y += height;
                matrices.Add(Matrix4x4.TRS(position, BasinSurface.Tilt(position), scale));
            }
        }
    }
}
