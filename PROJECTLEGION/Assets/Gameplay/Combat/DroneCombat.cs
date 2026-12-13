using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    internal struct Combatant : IComponentData
    {
        public bool Hostile;
        public int Health, Maximum, Damage;
        public float Range, Interval, SearchInterval;
        public float3 MuzzleLocal, CoreLocal;
        public double NextShot, NextSearch, ShowUntil;
        public Entity Target;
    }

    internal struct PulseEvent : IBufferElementData
    {
        public Entity Source, Target;
        public float3 From, To;
        public float CenterDistance;
        public bool Hostile, Destroyed;
        public int Damage;
    }

    internal static class DronePaint
    {
        // Preserve baked multi-material ranges and mesh indices. Clone only the reference table.
        internal static void Apply(EntityManager em, Entity root, Material hull, Material signal)
        {
            if (!em.HasBuffer<LinkedEntityGroup>(root)) { Paint(root); return; }
            using var group = em.GetBuffer<LinkedEntityGroup>(root).ToNativeArray(Allocator.Temp);
            foreach (var member in group) Paint(member.Value);

            void Paint(Entity part)
            {
                if (!em.HasComponent<RenderMeshArray>(part)) return;
                var array = em.GetSharedComponentManaged<RenderMeshArray>(part);
                var refs = (UnityObjectRef<Material>[])array.MaterialReferences.Clone();
                for (int i = 0; i < refs.Length; i++)
                    refs[i] = refs[i].Value.name == "Signals" ? signal : hull;
                em.SetSharedComponentManaged(part, new RenderMeshArray(refs, array.MeshReferences, array.MaterialMeshIndices));
            }
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(BasinProjectionSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    internal partial class DroneCombatSystem : SystemBase
    {
        private EntityQuery _units;
        internal BoxCollider[] Cover = System.Array.Empty<BoxCollider>();

        // Combat uses the basin's physical surface, not inflated navigation footprints.
        internal bool Clear(float3 from, float3 to)
        {
            float length = math.distance(from, to);
            if (length < .0001f) return true;
            var ray = new Ray(from, (to - from) / length);
            var basin = BasinSurface.Active;
            if (basin && basin.Ground && basin.Ground.Raycast(ray, out _, length)) return false;
            foreach (var box in Cover)
            {
                if (!box || !box.enabled || !box.gameObject.activeInHierarchy) continue;
                // Physics rays alone miss a source already inside a collider.
                if (box.bounds.Contains(from) && box.ClosestPoint(from) == (Vector3)from) return false;
                if (box.Raycast(ray, out _, length)) return false;
            }
            return true;
        }

        internal bool Visible(LocalTransform pose, Combatant state, Entity target, out float3 from, out float3 to)
        {
            var other = EntityManager.GetComponentData<LocalTransform>(target);
            return SightLine(pose, state, other.TransformPoint(EntityManager.GetComponentData<Combatant>(target).CoreLocal),
                out from, out to);
        }

        internal bool SightLine(LocalTransform pose, Combatant state, float3 core, out float3 from, out float3 to)
        {
            from = pose.TransformPoint(state.MuzzleLocal);
            to = core;
            return Clear(pose.TransformPoint(state.CoreLocal), from) && Clear(from, to);
        }
        protected override void OnCreate()
        {
            RequireForUpdate<PulseEvent>();
            _units = GetEntityQuery(typeof(Combatant), typeof(LocalTransform), typeof(UnitId));
        }

        protected override void OnUpdate()
        {
            var em = EntityManager;
            var events = SystemAPI.GetSingletonBuffer<PulseEvent>();
            events.Clear();
            double now = SystemAPI.Time.ElapsedTime;
            var snapshot = World.GetExistingSystemManaged<UnitSpatialGridSystem>().GetSnapshot();
            using var units = _units.ToEntityArray(Allocator.Temp);
            bool ready = false;
            foreach (var unit in units)
            {
                var state = em.GetComponentData<Combatant>(unit);
                var pose = em.GetComponentData<LocalTransform>(unit);
                var origin = pose.Position;
                if (state.Target != Entity.Null && !Valid(state.Target, state, origin))
                    state.Target = Entity.Null;
                if (state.Target == Entity.Null && now >= state.NextSearch)
                {
                    state.NextSearch = now + state.SearchInterval;
                    if (!ready) { snapshot.Build.Complete(); ready = true; }
                    // Grid precedes movement. Pad broad phase, then check current 3D range.
                    float best = float.MaxValue;
                    ulong id = ulong.MaxValue;
                    if (snapshot.Grid.TryQuery(origin.xz, state.Range + 1, unit, out var neighbors))
                    while (neighbors.MoveNext(out var entry))
                    {
                        var e = entry.Entity;
                        if (!Valid(e, state, origin)) continue;
                        float d = math.distancesq(origin, em.GetComponentData<LocalTransform>(e).Position);
                        ulong candidate = em.GetComponentData<UnitId>(e).Value;
                        if (d > best || (d == best && candidate >= id)) continue;
                        if (!Visible(pose, state, e, out _, out _)) continue;
                        best = d;
                        id = candidate;
                        state.Target = e;
                    }
                }
                // Stable first-contact delay breaks up synchronized fire across a row.
                if (state.Target != Entity.Null && state.NextShot == 0)
                    state.NextShot = now + (em.GetComponentData<UnitId>(unit).Value * 7 % 19) * state.Interval / 24;
                if (state.Target != Entity.Null && now >= state.NextShot)
                {
                    // Validate again on the actual damage tick, including a retained target.
                    if (Visible(pose, state, state.Target, out var from, out var to))
                    {
                        events.Add(new PulseEvent { Source = unit, Target = state.Target, From = from, To = to,
                            CenterDistance = math.distance(origin, em.GetComponentData<LocalTransform>(state.Target).Position),
                            Hostile = state.Hostile, Damage = state.Damage });
                        state.NextShot = now + state.Interval;
                    }
                    else
                    {
                        state.Target = Entity.Null;
                        state.NextSearch = now;
                    }
                }
                em.SetComponentData(unit, state);
            }

            // Simultaneous volley. Defer structural changes until all buffer reads finish.
            using var deaths = new NativeList<Entity>(Allocator.Temp);
            int shots = events.Length;
            for (int i = 0; i < shots; i++)
            {
                var hit = events[i];
                var victim = em.GetComponentData<Combatant>(hit.Target);
                if (victim.Health == 0) continue;
                victim.Health = math.max(0, victim.Health - hit.Damage);
                victim.ShowUntil = now + 2;
                em.SetComponentData(hit.Target, victim);
                if (victim.Health != 0) continue;
                deaths.Add(hit.Target);
                hit.Destroyed = true;
                events.Add(hit);
            }
            foreach (var dead in deaths) em.DestroyEntity(dead);
            if (deaths.Length == 0) return;
            foreach (var unit in units)
            {
                if (!em.HasComponent<Combatant>(unit)) continue;
                var state = em.GetComponentData<Combatant>(unit);
                if (state.Target == Entity.Null || em.HasComponent<Combatant>(state.Target)) continue;
                state.Target = Entity.Null;
                em.SetComponentData(unit, state);
            }
        }

        private bool Valid(Entity e, Combatant self, float3 origin) =>
            EntityManager.HasComponent<Combatant>(e) &&
            EntityManager.GetComponentData<Combatant>(e).Hostile != self.Hostile &&
            math.distancesq(origin, EntityManager.GetComponentData<LocalTransform>(e).Position) <= self.Range * self.Range;
    }
}
