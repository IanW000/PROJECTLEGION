using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace ProjectLegion.Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(UnitMoveCommandSystem))]
    [UpdateAfter(typeof(UnitSpatialGridSystem))]
    [UpdateBefore(typeof(UnitMovementSystem))]
    internal partial class UnitWaitingProbeSystem : SystemBase
    {
        private EntityQuery _units;

        protected override void OnCreate()
        {
            _units = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<UnitTag, UnitMoveTarget, UnitStats, LocalTransform>()
                .WithAllRW<UnitMovementProgress>().Build(this);
            RequireForUpdate(_units);
        }

        protected override void OnUpdate()
        {
            var detector = World.GetExistingSystemManaged<UnitStuckDetectionSystem>();
            var grid = World.GetExistingSystemManaged<UnitSpatialGridSystem>();
            float dt = SystemAPI.Time.DeltaTime;
            if (detector is not { Monitoring: true } || grid is not { Enabled: true } ||
                !(dt > 0f) || !math.isfinite(dt))
                return;

            var snapshot = grid.GetSnapshot();
            var job = new ProbeJob
            {
                Grid = snapshot.Grid,
                Entities = GetEntityTypeHandle(),
                Transforms = GetComponentTypeHandle<LocalTransform>(true),
                Targets = GetComponentTypeHandle<UnitMoveTarget>(true),
                Stats = GetComponentTypeHandle<UnitStats>(true),
                Progress = GetComponentTypeHandle<UnitMovementProgress>(),
                Navigation = GetComponentLookup<UnitNavigationState>(true),
                NavigationEnabled = World.GetExistingSystemManaged<UnitNavigationSystem>() is { NavigationEnabled: true },
                Epoch = detector.Epoch,
                Now = SystemAPI.Time.ElapsedTime,
                DeltaTime = dt,
                Settings = detector.Settings,
                Diameter = 2f * (World.GetExistingSystemManaged<UnitMovementSystem>()?.CollisionRadius ??
                    LocalAvoidanceSettings.Default.CollisionRadius)
            };
            Dependency = job.ScheduleParallel(_units, JobHandle.CombineDependencies(Dependency, snapshot.Build));
            snapshot.RegisterReader(Dependency);
        }

        [BurstCompile]
        private struct ProbeJob : IJobChunk
        {
            private static readonly ProfilerMarker Marker = new ProfilerMarker("RTS.Stuck.Probe");
            internal SpatialGrid Grid;
            [ReadOnly] internal EntityTypeHandle Entities;
            [ReadOnly] internal ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] internal ComponentTypeHandle<UnitMoveTarget> Targets;
            [ReadOnly] internal ComponentTypeHandle<UnitStats> Stats;
            internal ComponentTypeHandle<UnitMovementProgress> Progress;
            [ReadOnly] internal ComponentLookup<UnitNavigationState> Navigation;
            internal bool NavigationEnabled;
            internal StuckDetectionSettings Settings;
            internal uint Epoch;
            internal float Diameter;
            internal double Now;
            internal float DeltaTime;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 mask)
            {
                using var scope = Marker.Auto();
                var entities = chunk.GetNativeArray(Entities);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var targets = chunk.GetNativeArray(ref Targets);
                var stats = chunk.GetNativeArray(ref Stats);
                var progress = chunk.GetNativeArray(ref Progress);
                var units = new ChunkEntityEnumerator(useEnabledMask, mask, chunk.Count);
                while (units.NextEntityIndex(out int i))
                {
                    var state = progress[i];
                    if (!StuckProbe.IsWaiting(state, Epoch) || Now < state.NextProbe)
                        continue;
                    if (NavigationEnabled && Navigation.TryGetComponent(entities[i], out var nav) &&
                        nav.Recovery.OwnsSteering)
                        continue;
                    if (!UnitNavigationState.TrySteer(Navigation, NavigationEnabled, entities[i], targets[i].DestinationXZ,
                        out var steering, out bool finalStep))
                        continue;

                    state.ProbeCount++;
                    state.NextProbe = Now + math.max(Settings.ProbeInterval, state.RetryDelay);
                    float2 position = transforms[i].Position.xz;
                    float speed = stats[i].MovementSpeed;
                    uint candidates = 0;
                    float2 retryStep = default;
                    bool hasExit = NavigationEnabled && (!finalStep || Grid.IsUnitPositionClear(entities[i], steering, Diameter))
                        ? StuckProbe.TryNavigationStep(Grid, entities[i], position, steering, speed * DeltaTime,
                            Diameter, Settings.ProgressFraction, Navigation[entities[i]].Constraint, out retryStep)
                        : StuckProbe.HasExit(Grid, entities[i], position, steering, speed, Diameter, Settings.ProbeInterval,
                            out candidates, NavigationEnabled, NavigationEnabled ? Navigation[entities[i]].Constraint : default);
                    if (hasExit)
                    {
                        state.State = UnitMovementState.Retrying;
                        state.RetryStartedAt = Now;
                        state.RetryStep = retryStep;
                        // The first trial sample measures this step from the last waiting pose.
                        state.WindowStart = position;
                        state.PreviousPosition = position;
                        state.StartDistance = math.distance(position, steering);
                        state.WindowSeconds = 0f;
                        state.Travel = 0f;
                    }
                    state.ProbeCandidates += candidates;
                    progress[i] = state;
                }
            }
        }
    }

    internal static class StuckProbe
    {
        internal static bool IsWaiting(UnitMovementProgress progress, uint epoch)
            => progress.Epoch == epoch && progress.State == UnitMovementState.Waiting;

        internal static float Reach(float distance, float speed, float diameter, float interval)
            => math.min(distance, math.clamp(speed * interval, diameter * 0.5f, diameter));

        internal static bool HasExit(SpatialGrid grid, Entity entity, float2 position, float2 target,
            float speed, float diameter, float interval, out uint candidates,
            bool constrain = false, NavigationMovementConstraint constraint = default)
        {
            candidates = 0;
            float distance = math.distance(position, target);
            if (!(distance > 0f) || !math.isfinite(distance) || !(speed > 0f) || !math.isfinite(speed))
                return false;
            float length = Reach(distance, speed, diameter, interval);
            float2 heading = (target - position) / distance;
            if (Probe(grid, entity, position, heading * length, diameter, constrain, constraint, ref candidates))
                return true;

            // A lateral opening cannot unblock a target slot that is still occupied.
            if (distance <= length && !PathIsClear(grid, entity, target, float2.zero, diameter, ref candidates))
                return false;

            float2 side = new float2(heading.y, -heading.x) * 0.85f;
            return Probe(grid, entity, position, math.normalize(heading + side) * length, diameter,
                       constrain, constraint, ref candidates) ||
                   Probe(grid, entity, position, math.normalize(heading - side) * length, diameter,
                       constrain, constraint, ref candidates);
        }

        internal static bool TryNavigationStep(SpatialGrid grid, Entity unit, float2 position, float2 target,
            float stepLength, float diameter, float progressFraction, NavigationMovementConstraint constraint,
            out float2 accepted, bool preferClearance = true)
        {
            accepted = default;
            float2 offset = target - position;
            float distance = math.length(offset);
            float length = math.min(distance, stepLength);
            if (!(length > 0f) || !math.isfinite(length))
                return false;

            float2 forward = offset / distance;
            float2 side = new float2(forward.y, -forward.x);
            float minimum = length * progressFraction;
            float bestScore = 0f;
            for (int direction = 0; direction < 7; direction++)
            {
                float2 heading = direction switch
                {
                    0 => forward,
                    1 => math.normalize(forward + .85f * side),
                    2 => math.normalize(forward - .85f * side),
                    3 => side,
                    4 => -side,
                    // Two contacts on opposite sides can leave an exact cardinal exit.
                    5 => new float2(math.sign(forward.x), 0f),
                    _ => new float2(0f, math.sign(forward.y))
                };
                EvaluateNavigationStep(grid, unit, position, heading * length, diameter, constraint, forward,
                    minimum, ref bestScore, ref accepted);
                if (!preferClearance && bestScore > 0f) return true;
            }
            // At contact the tangent of the actual blocker can differ from the
            // tangent of the waypoint heading, especially on a bend.
            if (grid.TryQuery(position, diameter + length, unit, out var neighbors))
            {
                float closestSq = float.PositiveInfinity;
                float2 away = default;
                while (neighbors.MoveNext(out var neighbor))
                {
                    float2 separation = position - neighbor.PositionXZ;
                    float distanceSq = math.lengthsq(separation);
                    if (distanceSq > 0f && distanceSq < closestSq && math.dot(separation, forward) < 0f)
                    {
                        closestSq = distanceSq;
                        away = separation;
                    }
                }
                if (closestSq < float.PositiveInfinity)
                {
                    away = math.normalize(away);
                    float2 tangent = new float2(away.y, -away.x);
                    if (math.dot(tangent, forward) < 0f) tangent = -tangent;
                    EvaluateNavigationStep(grid, unit, position, math.normalize(tangent + .1f * away) * length,
                        diameter, constraint, forward, minimum, ref bestScore, ref accepted);
                    if (!preferClearance && bestScore > 0f) return true;
                    EvaluateNavigationStep(grid, unit, position, math.normalize(-tangent + .1f * away) * length,
                        diameter, constraint, forward, minimum, ref bestScore, ref accepted);
                }
            }
            return bestScore > 0f;
        }

        private static void EvaluateNavigationStep(SpatialGrid grid, Entity unit, float2 position, float2 step, float diameter,
            NavigationMovementConstraint constraint, float2 forward, float minimum, ref float bestScore, ref float2 accepted)
        {
            float2 candidate = constraint.LimitStep(grid, unit, position, step, diameter);
            float distance = math.length(candidate);
            if (distance < minimum) return;
            // Reward getting clear of the contact as well as progressing along the route.
            // Iteration order breaks ties reproducibly.
            float score = distance + math.dot(candidate, forward);
            if (score <= bestScore) return;
            bestScore = score;
            accepted = candidate;
        }

        private static bool Probe(SpatialGrid grid, Entity entity, float2 position, float2 step, float diameter,
            bool constrain, NavigationMovementConstraint constraint, ref uint candidates) =>
            (!constrain || constraint.Allows(position, position + step)) &&
            PathIsClear(grid, entity, position, step, diameter, ref candidates);

        internal static bool PathIsClear(SpatialGrid grid, Entity entity, float2 position, float2 step, float diameter)
        {
            uint candidates = 0;
            return PathIsClear(grid, entity, position, step, diameter, ref candidates);
        }

        private static bool PathIsClear(SpatialGrid grid, Entity entity, float2 position, float2 step, float diameter,
            ref uint scanned)
        {
            float stepSquared = math.lengthsq(step);
            if (!grid.TryQuery(position, math.sqrt(stepSquared) + diameter, entity, out var candidates))
                return false;

            float diameterSquared = diameter * diameter;
            while (candidates.MoveNext(out var candidate))
            {
                float2 offset = position - candidate.PositionXZ;
                float along = math.dot(offset, step);
                float closest = stepSquared > 0f ? math.saturate(-along / stepSquared) : 0f;
                if (math.lengthsq(offset + step * closest) >= diameterSquared)
                    continue;

                // Permit an exit that only reduces an existing penetration.
                if (stepSquared > 0f && along >= 0f && math.lengthsq(offset) < diameterSquared)
                    continue;
                scanned += (uint)candidates.CandidateCount;
                return false;
            }
            scanned += (uint)candidates.CandidateCount;
            return true;
        }
    }
}
