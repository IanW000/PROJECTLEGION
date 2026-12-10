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
    [UpdateBefore(typeof(TransformSystemGroup))]
    internal partial class UnitMovementSystem : SystemBase
    {
        private const float TurnSpeedRadians = 4f * math.PI;
        private EntityQuery _movingUnits;
        private EntityQuery _avoidingUnits;
        private NativeParallelMultiHashMap<int2, SpatialGridEntry> _emptyGrid;
        private LocalAvoidanceSettings _avoidance = LocalAvoidanceSettings.Default;
        internal float CollisionRadius => _avoidance.CollisionRadius;
        internal bool CalculatedAvoidance { get; private set; }

        protected override void OnStopRunning() => CalculatedAvoidance = false;

        internal void ConfigureAvoidance(LocalAvoidanceSettings settings) => _avoidance = settings.Validated();

        protected override void OnCreate()
        {
            _movingUnits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<UnitTag, UnitStats>().WithAllRW<LocalTransform, UnitMoveTarget>().Build(this);
            _avoidingUnits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<UnitTag, UnitStats, LocalTransform, UnitMoveTarget>().WithAllRW<UnitAvoidanceVelocity>().Build(this);
            RequireForUpdate(_movingUnits);
            _emptyGrid = new NativeParallelMultiHashMap<int2, SpatialGridEntry>(1, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            Dependency.Complete();
            DisposeExperimentalPair();
            DisposeExperimentalGroup();
            _emptyGrid.Dispose();
        }

        protected override void OnUpdate()
        {
            CalculatedAvoidance = false;
            float deltaTime = SystemAPI.Time.DeltaTime;
            if (!(deltaTime > 0f) || !math.isfinite(deltaTime))
            {
                if (_pairState.IsCreated) _pairHistoryGap = true;
                if (_groupMembers.IsCreated) _groupHistoryGap = true;
                return;
            }

            bool manageArrival = World.GetExistingSystemManaged<UnitArrivalSystem>() is { Managing: true };
            bool navigationEnabled = World.GetExistingSystemManaged<UnitNavigationSystem>() is { NavigationEnabled: true };
            var grid = _avoidance.EnableLocalAvoidance || manageArrival || navigationEnabled
                ? World.GetExistingSystemManaged<UnitSpatialGridSystem>() : null;
            var detector = World.GetExistingSystemManaged<UnitStuckDetectionSystem>();
            bool respectWaiting = detector is { Monitoring: true };
            uint epoch = respectWaiting ? detector.Epoch : 0;
            var progress = GetComponentLookup<UnitMovementProgress>(true);
            bool calculateAvoidance = grid is { Enabled: true } && !_avoidingUnits.IsEmptyIgnoreFilter;
            CalculatedAvoidance = calculateAvoidance;
            bool hasGrid = grid is { Enabled: true };
            var snapshot = hasGrid ? grid.GetSnapshot() : default;
            if (calculateAvoidance)
            {
                var calculate = new CalculateAvoidanceJob
                {
                    Grid = snapshot.Grid,
                    Entities = GetEntityTypeHandle(),
                    Transforms = GetComponentTypeHandle<LocalTransform>(true),
                    Targets = GetComponentTypeHandle<UnitMoveTarget>(true),
                    Stats = GetComponentTypeHandle<UnitStats>(true),
                    TargetLookup = GetComponentLookup<UnitMoveTarget>(true),
                    StatsLookup = GetComponentLookup<UnitStats>(true),
                    Progress = progress,
                    Navigation = GetComponentLookup<UnitNavigationState>(true),
                    NavigationEnabled = navigationEnabled,
                    Arrival = GetComponentLookup<UnitArrivalState>(true),
                    ManageArrival = manageArrival,
                    UseSteering = _avoidance.EnableLocalAvoidance,
                    RespectWaiting = respectWaiting,
                    Epoch = epoch,
                    Results = GetComponentTypeHandle<UnitAvoidanceVelocity>(),
                    Settings = _avoidance,
                    DeltaTime = deltaTime
                };
                Dependency = calculate.ScheduleParallel(_avoidingUnits, JobHandle.CombineDependencies(Dependency, snapshot.Build));
                snapshot.RegisterReader(Dependency);
            }

            bool useOccupancy = navigationEnabled && hasGrid;
            var applyInput = useOccupancy ? JobHandle.CombineDependencies(Dependency, snapshot.Build) : Dependency;
            var apply = new MoveUnitsJob
            {
                Grid = useOccupancy ? snapshot.Grid : new SpatialGrid(_emptyGrid.AsReadOnly(), 1f),
                HasGrid = useOccupancy,
                Diameter = 2f * _avoidance.CollisionRadius,
                Targets = GetComponentTypeHandle<UnitMoveTarget>(),
                Transforms = GetComponentTypeHandle<LocalTransform>(),
                Stats = GetComponentTypeHandle<UnitStats>(true),
                Avoidance = GetComponentTypeHandle<UnitAvoidanceVelocity>(),
                Arrival = GetComponentTypeHandle<UnitArrivalState>(),
                Progress = progress,
                Navigation = GetComponentLookup<UnitNavigationState>(true),
                NavigationEnabled = navigationEnabled,
                Entities = GetEntityTypeHandle(),
                RespectWaiting = respectWaiting,
                Epoch = epoch,
                UseAvoidance = calculateAvoidance,
                RequireArrivalSafety = manageArrival || navigationEnabled,
                RankBlockedSteps = respectWaiting && _avoidance.EnableLocalAvoidance,
                Now = SystemAPI.Time.ElapsedTime,
                ProgressFraction = detector?.Settings.ProgressFraction ?? StuckDetectionSettings.Default.ProgressFraction,
                DeltaTime = deltaTime
            };
            Dependency = _pairState.IsCreated
                ? ScheduleExperimentalPair(apply, snapshot, hasGrid, applyInput)
                : _groupMembers.IsCreated
                    ? ScheduleExperimentalGroup(apply, hasGrid, applyInput)
                    : apply.ScheduleParallel(_movingUnits, applyInput);
            if (useOccupancy) snapshot.RegisterReader(Dependency);
        }

        [BurstCompile]
        private struct CalculateAvoidanceJob : IJobChunk
        {
            private static readonly ProfilerMarker Marker = new ProfilerMarker("RTS.Avoidance.Calculate");

            public SpatialGrid Grid;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<UnitMoveTarget> Targets;
            [ReadOnly] public ComponentTypeHandle<UnitStats> Stats;
            [ReadOnly] public ComponentLookup<UnitMoveTarget> TargetLookup;
            [ReadOnly] public ComponentLookup<UnitStats> StatsLookup;
            [ReadOnly] public ComponentLookup<UnitMovementProgress> Progress;
            [ReadOnly] public ComponentLookup<UnitNavigationState> Navigation;
            public bool NavigationEnabled;
            [ReadOnly] public ComponentLookup<UnitArrivalState> Arrival;
            public bool ManageArrival;
            public bool UseSteering;
            public bool RespectWaiting;
            public uint Epoch;
            public ComponentTypeHandle<UnitAvoidanceVelocity> Results;
            public LocalAvoidanceSettings Settings;
            public float DeltaTime;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                using var scope = Marker.Auto();
                var entities = chunk.GetNativeArray(Entities);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var targets = chunk.GetNativeArray(ref Targets);
                var stats = chunk.GetNativeArray(ref Stats);
                var results = chunk.GetNativeArray(ref Results);
                var units = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (units.NextEntityIndex(out int index))
                {
                    Entity entity = entities[index];
                    bool canSteer = UnitNavigationState.TrySteer(Navigation, NavigationEnabled, entity, targets[index].DestinationXZ,
                        out var steering, out bool finalStep);
                    results[index] = !canSteer ? new UnitAvoidanceVelocity { Mode = AvoidanceMove.Hold } :
                        IsWaiting(entity) ? default :
                        Calculate(entity, transforms[index].Position.xz, steering, stats[index].MovementSpeed, finalStep);
                }
            }

            private UnitAvoidanceVelocity Calculate(Entity entity, float2 position, float2 destination, float speed, bool finalStep)
            {
                bool managed = finalStep && ManageArrival && Arrival.TryGetComponent(entity, out var state) && state.HasCommand;
                if (!UseSteering && !managed && !(NavigationEnabled && finalStep))
                    return default;

                float2 offset = destination - position;
                float distance = math.length(offset);
                if (!math.isfinite(distance) || !math.isfinite(speed) || speed < 0f)
                    return new UnitAvoidanceVelocity { Mode = AvoidanceMove.Hold };
                if ((distance == 0f && !managed && !NavigationEnabled) || (distance > 0f && speed == 0f))
                    return default;

                float2 desired = LocalAvoidance.DesiredVelocity(offset, speed, DeltaTime);
                bool canReach = distance <= speed * DeltaTime;
                if (canReach && finalStep)
                {
                    var arrival = CheckArrival(entity, position, destination, distance);
                    if (arrival != AvoidanceMove.Steer)
                        return new UnitAvoidanceVelocity { Mode = arrival };
                }
                if (!UseSteering)
                    return new UnitAvoidanceVelocity { Mode = canReach && finalStep ? AvoidanceMove.Hold : AvoidanceMove.Direct };

                float2 steering = float2.zero;
                var nearest = LocalAvoidance.FindNearest(Grid, entity, position, Settings, out _);
                // Pairwise yielding can stack into persistent braking in crowds.
                bool allowCrossingYield = nearest.Length <= LocalAvoidance.SparseCrossingNeighborLimit;
                for (int i = 0; i < nearest.Length; i++)
                {
                    var other = nearest[i].Entry;
                    steering += LocalAvoidance.Steering(entity, position, desired, other.Entity,
                        other.PositionXZ, GetDesiredVelocity(other), Settings, allowCrossingYield);
                }

                if (math.all(steering == float2.zero))
                    return new UnitAvoidanceVelocity { Mode = canReach && finalStep ? AvoidanceMove.Hold : AvoidanceMove.Direct };

                float2 velocity = LocalAvoidance.ClampLength(desired + steering * speed, math.length(desired));
                return new UnitAvoidanceVelocity { Velocity = velocity, Mode = AvoidanceMove.Steer };
            }

            private AvoidanceMove CheckArrival(Entity entity, float2 position, float2 destination, float distance)
            {
                float diameter = 2f * Settings.CollisionRadius;
                float diameterSquared = diameter * diameter;
                // Cover the whole static sweep even if its end lies outside the steering radius.
                // Arrival safety scans all candidates in this query. Top-K is only for steering.
                float searchRadius = math.max(Settings.NeighborRadius, distance + diameter);
                if (!Grid.TryQuery(position, searchRadius, entity, out var candidates))
                    return AvoidanceMove.Hold;

                float2 step = destination - position;
                bool pathConflict = false;
                while (candidates.MoveNext(out var other))
                {
                    if (math.distancesq(destination, other.PositionXZ) < diameterSquared)
                        return AvoidanceMove.Hold;

                    if (pathConflict)
                        continue;

                    // Calculate runs before anybody applies movement. Approximate an active neighbor's
                    // path using its target-limited desired step; a stationary neighbor has zero step.
                    float2 relativeStart = position - other.PositionXZ;
                    float2 relativeStep = step - GetDesiredVelocity(other) * DeltaTime;
                    float lengthSquared = math.lengthsq(relativeStep);
                    float time = lengthSquared > 0f
                        ? math.saturate(-math.dot(relativeStart, relativeStep) / lengthSquared)
                        : 0f;
                    pathConflict = math.lengthsq(relativeStart + relativeStep * time) < diameterSquared;
                }

                return pathConflict ? AvoidanceMove.Steer : AvoidanceMove.Direct;
            }

            private float2 GetDesiredVelocity(SpatialGridEntry other)
            {
                if (!IsWaiting(other.Entity) && TargetLookup.TryGetComponent(other.Entity, out var target) &&
                    TargetLookup.IsComponentEnabled(other.Entity) &&
                    StatsLookup.TryGetComponent(other.Entity, out var stats))
                {
                    if (!UnitNavigationState.TrySteer(Navigation, NavigationEnabled, other.Entity, target.DestinationXZ, out var steering, out _))
                        return float2.zero;
                    return LocalAvoidance.DesiredVelocity(steering - other.PositionXZ,
                        stats.MovementSpeed, DeltaTime);
                }
                return float2.zero;
            }

            private bool IsWaiting(Entity entity) => RespectWaiting &&
                Progress.TryGetComponent(entity, out var progress) && StuckProbe.IsWaiting(progress, Epoch);
        }

        [BurstCompile]
        private struct MoveUnitsJob : IJobChunk
        {
            private static readonly ProfilerMarker Marker = new ProfilerMarker("RTS.Movement.Apply");

            public SpatialGrid Grid;
            public bool HasGrid;
            public float Diameter;
            public ComponentTypeHandle<UnitMoveTarget> Targets;
            public ComponentTypeHandle<LocalTransform> Transforms;
            [ReadOnly] public ComponentTypeHandle<UnitStats> Stats;
            public ComponentTypeHandle<UnitAvoidanceVelocity> Avoidance;
            public ComponentTypeHandle<UnitArrivalState> Arrival;
            [ReadOnly] public ComponentLookup<UnitMovementProgress> Progress;
            [ReadOnly] public ComponentLookup<UnitNavigationState> Navigation;
            public bool NavigationEnabled;
            [ReadOnly] public EntityTypeHandle Entities;
            public bool RespectWaiting;
            public uint Epoch;
            public bool UseAvoidance;
            public bool RequireArrivalSafety;
            public bool RankBlockedSteps;
            public double Now;
            public float ProgressFraction;
            public float DeltaTime;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                using var scope = Marker.Auto();
                var targets = chunk.GetNativeArray(ref Targets);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var stats = chunk.GetNativeArray(ref Stats);
                var entities = chunk.GetNativeArray(Entities);
                bool hasAvoidance = chunk.Has(ref Avoidance);
                bool hasArrival = chunk.Has(ref Arrival);
                bool useAvoidance = UseAvoidance && hasAvoidance;
                var avoidance = hasAvoidance ? chunk.GetNativeArray(ref Avoidance) : default;
                var arrival = hasArrival ? chunk.GetNativeArray(ref Arrival) : default;
                var units = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (units.NextEntityIndex(out int index))
                {
                    Entity entity = entities[index];
                    if (!UnitNavigationState.TrySteer(Navigation, NavigationEnabled, entity, targets[index].DestinationXZ,
                        out var destination, out bool finalStep))
                        continue;
                    UnitNavigationState navigation = default;
                    bool constrained = NavigationEnabled && Navigation.TryGetComponent(entity, out navigation) && navigation.Active;
                    LocalTransform transform = transforms[index];
                    if (constrained && navigation.Recovery.OwnsSteering)
                    {
                        if (!HasGrid)
                            continue;
                        float recoveryStep = math.min(UnitNavigationRecoverySystem.StepLimit,
                            math.max(0f, stats[index].MovementSpeed) * DeltaTime);
                        float2 proposedRecovery = LocalAvoidance.ClampLength(
                            navigation.Recovery.Target - transform.Position.xz, recoveryStep);
                        float2 appliedRecovery = navigation.MovementConstraint.LimitStep(
                            Grid, entity, transform.Position.xz, proposedRecovery, Diameter);
                        if (math.any(appliedRecovery != float2.zero))
                        {
                            Turn(ref transform, appliedRecovery);
                            transform.Position.xz += appliedRecovery;
                            transforms[index] = transform;
                        }
                        continue;
                    }
                    bool finishInPlace = constrained && finalStep && HasGrid &&
                        transform.Position.xz.Equals(destination) && Grid.IsUnitPositionClear(entity, destination, Diameter);
                    if (!finishInPlace && RespectWaiting && Progress.TryGetComponent(entity, out var progress) &&
                        StuckProbe.IsWaiting(progress, Epoch))
                        continue;
                    var planned = useAvoidance && !finishInPlace ? avoidance[index] : default;
                    if (constrained && !finishInPlace && RespectWaiting && Progress.TryGetComponent(entity, out var retry) &&
                        retry.State == UnitMovementState.Retrying && retry.RetryStartedAt == Now &&
                        math.any(retry.RetryStep != float2.zero))
                        planned = new UnitAvoidanceVelocity { Mode = AvoidanceMove.Steer, Velocity = retry.RetryStep / DeltaTime };
                    if (planned.Mode == AvoidanceMove.Hold)
                    {
                        if (!constrained || !finalStep || !HasGrid ||
                            !Grid.IsUnitPositionClear(entity, destination, Diameter) ||
                            !StuckProbe.TryNavigationStep(Grid, entity, transform.Position.xz, destination,
                                stats[index].MovementSpeed * DeltaTime, Diameter, ProgressFraction,
                                navigation.Constraint, out var exit, preferClearance: RankBlockedSteps))
                            continue;
                        planned = new UnitAvoidanceVelocity { Mode = AvoidanceMove.Steer, Velocity = exit / DeltaTime };
                    }
                    if (planned.Mode == AvoidanceMove.Steer)
                    {
                        float2 displacement = planned.Velocity * DeltaTime;
                        if (constrained)
                        {
                            displacement = LocalAvoidance.ClampLength(displacement,
                                math.distance(destination, transform.Position.xz));
                            displacement = LimitNavigationStep(entity, transform.Position.xz, displacement, navigation.Constraint,
                                destination, finalStep, math.max(0f, stats[index].MovementSpeed) * DeltaTime);
                        }
                        if (math.any(displacement != float2.zero))
                        {
                            Turn(ref transform, displacement);
                            transform.Position.xz += displacement;
                            transforms[index] = transform;
                        }
                        continue;
                    }

                    float2 offset = destination - transform.Position.xz;
                    float distance = math.length(offset);
                    float step = math.max(0f, stats[index].MovementSpeed) * DeltaTime;
                    if (finalStep && !finishInPlace && RequireArrivalSafety && !useAvoidance &&
                        (NavigationEnabled || hasArrival && arrival[index].HasCommand) &&
                        distance <= step)
                        continue;
                    if (constrained)
                    {
                        if (!(step >= 0f) || !math.isfinite(distance)) continue;
                        float2 next = distance <= step ? destination : transform.Position.xz + offset * (step / distance);
                        if (HasGrid)
                        {
                            float2 proposed = next - transform.Position.xz;
                            float2 allowed = LimitNavigationStep(entity, transform.Position.xz, proposed, navigation.Constraint,
                                destination, finalStep, step);
                            if (!allowed.Equals(proposed)) next = transform.Position.xz + allowed;
                        }
                        else next = transform.Position.xz;
                        float2 displacement = next - transform.Position.xz;
                        if (math.any(displacement != float2.zero)) Turn(ref transform, displacement);
                        transform.Position.xz = next;
                        transforms[index] = transform;
                        if (!finalStep || !next.Equals(destination)) continue;
                    }
                    else if (distance > 0f && step > 0f)
                        Turn(ref transform, offset);

                    if (distance <= step)
                    {
                        transform.Position.xz = destination;
                        if (hasAvoidance)
                            avoidance[index] = default;
                        if (hasArrival)
                        {
                            var state = arrival[index];
                            if (state.HasCommand)
                            {
                                state.Status = state.AlternativeIndex == 0
                                    ? ArrivalStatus.OriginalCompleted : ArrivalStatus.AlternativeCompleted;
                                state.AlternativeIndex = 0;
                                state.OccupiedSince = state.QueuedSince = state.NextRequest = state.LastProgressTime = 0;
                                arrival[index] = state;
                            }
                        }
                        chunk.SetComponentEnabled(ref Targets, index, false);
                    }
                    else if (step > 0f)
                    {
                        transform.Position.xz += offset * (step / distance);
                    }
                    else
                    {
                        continue;
                    }

                    transforms[index] = transform;
                }
            }

            private float2 LimitNavigationStep(Entity entity, float2 position, float2 step,
                NavigationMovementConstraint constraint, float2 destination, bool finalStep, float stepLength)
            {
                if (!HasGrid) return float2.zero;
                float2 allowed = constraint.LimitStep(Grid, entity, position, step, Diameter);
                float minimum = RankBlockedSteps
                    ? math.length(step) * (1f - ProgressFraction)
                    : math.min(stepLength, math.distance(position, destination)) * ProgressFraction;
                if (math.lengthsq(allowed) < minimum * minimum &&
                    (!finalStep || Grid.IsUnitPositionClear(entity, destination, Diameter)) &&
                    StuckProbe.TryNavigationStep(Grid, entity, position, destination, stepLength, Diameter,
                        ProgressFraction, constraint, out var alternative, preferClearance: RankBlockedSteps))
                {
                    float2 forward = math.normalizesafe(destination - position);
                    if (!RankBlockedSteps || math.length(alternative) + math.dot(alternative, forward) >
                        math.length(allowed) + math.dot(allowed, forward))
                        return alternative;
                }
                return allowed;
            }

            internal void Turn(ref LocalTransform transform, float2 direction)
            {
                float3 forward = math.forward(transform.Rotation);
                float currentYaw = math.atan2(forward.x, forward.z);
                float desiredYaw = math.atan2(direction.x, direction.y);
                float difference = desiredYaw - currentYaw;
                float shortestTurn = math.atan2(math.sin(difference), math.cos(difference));
                float turnLimit = TurnSpeedRadians * DeltaTime;
                transform.Rotation = quaternion.RotateY(currentYaw + math.clamp(shortestTurn, -turnLimit, turnLimit));
            }
        }
    }
}
