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

#if UNITY_EDITOR
        internal enum FinalApproachTraceStatus : byte { NotEligible, Waiting, Held, Invalid, Stationary, Moved, Completed, StaleIdentity, StaleRoute }

        internal struct FinalApproachTrace : IComponentData
        {
            internal Entity Entity, RouteOwner;
            internal ulong UnitId, Epoch, NavigationCommand, RouteVersion;
            internal uint SpawnGeneration, TargetVersion, ArrivalCommand;
            internal int RouteSlot;
            internal NavigationMoveStatus Owner;
            internal FinalApproachTraceStatus Status;
            internal bool CandidateComputed, Committed, TargetEnabledAfter;
            internal bool EndpointAvailable, RequestedStaticLegal, CandidateStaticLegal, UsedAlternativeStep;
            internal ArrivalStatus ArrivalAfter;
            internal float2 Start, Steering, RequestedStep, Endpoint, Displacement, TurnDirection, ActualEndpoint;
            internal quaternion InputRotation, ActualRotation;
        }

        private Entity _finalTraceEntity;
        private ulong _finalTraceId;
        private uint _finalTraceSpawnGeneration;
        internal ulong FinalTraceEpoch { get; private set; }

        internal void ConfigureFinalApproachTrace(Entity entity)
        {
            if (_finalTraceEntity != Entity.Null || World == World.DefaultGameObjectInjectionWorld ||
                (World.Flags & WorldFlags.Game) == WorldFlags.Game)
                throw new System.InvalidOperationException("The trace is limited to one entity in an isolated Editor World.");
            _finalTraceId = EntityManager.GetComponentData<UnitId>(entity).Value;
            _finalTraceSpawnGeneration = World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0;
            EntityManager.AddComponent<FinalApproachTrace>(entity);
            _finalTraceEntity = entity;
        }
#endif

        protected override void OnStopRunning()
        {
            CalculatedAvoidance = false;
#if UNITY_EDITOR
            // Losing the final MoveTarget can stop the whole job. Invalidate the last
            // sample even though no new chunk iteration will overwrite it.
            if (_finalTraceEntity != Entity.Null) FinalTraceEpoch++;
#endif
        }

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
#if UNITY_EDITOR
            if (_finalTraceEntity != Entity.Null) FinalTraceEpoch++;
#endif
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
            SystemAPI.TryGetSingleton<TitanWalker>(out var heavy);
            var apply = new MoveUnitsJob
            {
                Heavy = heavy,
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
#if UNITY_EDITOR
                TraceHandle = GetComponentTypeHandle<FinalApproachTrace>(),
                TraceIds = GetComponentTypeHandle<UnitId>(true),
                TraceEntity = _finalTraceEntity, TraceId = _finalTraceId, TraceEpoch = FinalTraceEpoch,
                TraceExpectedGeneration = _finalTraceSpawnGeneration,
                TraceSpawnGeneration = _finalTraceEntity != Entity.Null ?
                    World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0 : 0,
#endif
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
            public TitanWalker Heavy;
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
#if UNITY_EDITOR
            public ComponentTypeHandle<FinalApproachTrace> TraceHandle;
            [ReadOnly] public ComponentTypeHandle<UnitId> TraceIds;
            public Entity TraceEntity;
            public ulong TraceId, TraceEpoch;
            public uint TraceSpawnGeneration, TraceExpectedGeneration;
#endif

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
#if UNITY_EDITOR
                bool hasTrace = TraceEntity != Entity.Null && chunk.Has(ref TraceHandle);
                var traces = hasTrace ? chunk.GetNativeArray(ref TraceHandle) : default;
                bool hasTraceIds = hasTrace && chunk.Has(ref TraceIds);
                var traceIds = hasTraceIds ? chunk.GetNativeArray(ref TraceIds) : default;
#endif
                var units = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (units.NextEntityIndex(out int index))
                {
                    Entity entity = entities[index];
#if UNITY_EDITOR
                    bool traceThis = hasTrace && entity == TraceEntity;
                    if (traceThis)
                    {
                        ulong id = hasTraceIds ? traceIds[index].Value : 0;
                        traceThis = hasTraceIds && id == TraceId && TraceSpawnGeneration == TraceExpectedGeneration;
                        traces[index] = new FinalApproachTrace
                        {
                            Entity = entity, UnitId = id, Epoch = TraceEpoch, SpawnGeneration = TraceSpawnGeneration,
                            Status = traceThis ? FinalApproachTraceStatus.NotEligible : FinalApproachTraceStatus.StaleIdentity,
                            Start = transforms[index].Position.xz, InputRotation = transforms[index].Rotation
                        };
                    }
#endif
                    if (!UnitNavigationState.TrySteer(Navigation, NavigationEnabled, entity, targets[index].DestinationXZ,
                        out var destination, out bool finalStep))
                        continue;
                    UnitNavigationState navigation = default;
                    bool constrained = NavigationEnabled && Navigation.TryGetComponent(entity, out navigation) && navigation.Active;
                    LocalTransform transform = transforms[index];
#if UNITY_EDITOR
                    if (traceThis && finalStep && constrained &&
                        (!math.all(math.isfinite(transform.Position.xz) & math.isfinite(destination)) ||
                         !math.isfinite(stats[index].MovementSpeed)))
                    {
                        var trace = traces[index];
                        trace.Status = FinalApproachTraceStatus.Invalid;
                        traces[index] = trace;
                    }
#endif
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
                            if (Heavy.Reject(transform.Position.xz,transform.Position.xz+appliedRecovery,Diameter)) continue;
                            transform.Position.xz += appliedRecovery;
                            transforms[index] = transform;
                        }
                        continue;
                    }
                    bool finishInPlace = constrained && finalStep && HasGrid &&
                        transform.Position.xz.Equals(destination) && Grid.IsUnitPositionClear(entity, destination, Diameter);
                    if (!finishInPlace && RespectWaiting && Progress.TryGetComponent(entity, out var progress) &&
                        StuckProbe.IsWaiting(progress, Epoch))
                    {
#if UNITY_EDITOR
                        if (traceThis)
                        {
                            var trace = traces[index];
                            if (trace.Status != FinalApproachTraceStatus.Invalid)
                                trace.Status = FinalApproachTraceStatus.Waiting;
                            traces[index] = trace;
                        }
#endif
                        continue;
                    }
                    var planned = useAvoidance && !finishInPlace ? avoidance[index] : default;
                    UnitMovementProgress retry = default;
                    bool retryOverride = constrained && !finishInPlace && RespectWaiting && Progress.TryGetComponent(entity, out retry) &&
                        retry.State == UnitMovementState.Retrying && retry.RetryStartedAt == Now &&
                        math.any(retry.RetryStep != float2.zero);
                    if (retryOverride)
                        planned = new UnitAvoidanceVelocity { Mode = AvoidanceMove.Steer, Velocity = retry.RetryStep / DeltaTime };
                    if (planned.Mode == AvoidanceMove.Hold)
                    {
                        if (!constrained || !finalStep || !HasGrid ||
                            !Grid.IsUnitPositionClear(entity, destination, Diameter) ||
                            !StuckProbe.TryNavigationStep(Grid, entity, transform.Position.xz, destination,
                                stats[index].MovementSpeed * DeltaTime, Diameter, ProgressFraction,
                                navigation.Constraint, out var exit, preferClearance: RankBlockedSteps))
                        {
#if UNITY_EDITOR
                            if (traceThis)
                            {
                                var trace = traces[index];
                                if (trace.Status != FinalApproachTraceStatus.Invalid)
                                    trace.Status = FinalApproachTraceStatus.Held;
                                traces[index] = trace;
                            }
#endif
                            continue;
                        }
                        planned = new UnitAvoidanceVelocity { Mode = AvoidanceMove.Steer, Velocity = exit / DeltaTime };
                    }
                    if (constrained && finalStep && !retryOverride)
                    {
                        var candidate = ComputeFinalApproachCandidate(entity, transform.Position.xz, destination, navigation.Constraint,
                            stats[index].MovementSpeed, planned, finishInPlace, useAvoidance,
                            out var requestedStep, out bool usedAlternative);
#if UNITY_EDITOR
                        if (traceThis)
                        {
                            var trace = traces[index];
                            trace.NavigationCommand = navigation.Command;
                            trace.ArrivalCommand = hasArrival ? arrival[index].CommandVersion : 0;
                            trace.TargetVersion = navigation.TargetVersion;
                            trace.RouteOwner = navigation.Owner;
                            trace.RouteVersion = navigation.SlotVersion;
                            trace.RouteSlot = navigation.Slot;
                            trace.Owner = navigation.Status;
                            trace.Steering = destination;
                            traceThis = navigation.Owner == entity && navigation.Command != 0 &&
                                navigation.TargetVersion != 0 && navigation.SlotVersion != 0;
                            bool invalidInput = trace.Status == FinalApproachTraceStatus.Invalid;
                            trace.Status = candidate.Outcome switch
                            {
                                FinalApproachOutcome.Held => FinalApproachTraceStatus.Held,
                                FinalApproachOutcome.Invalid => FinalApproachTraceStatus.Invalid,
                                FinalApproachOutcome.Stationary => FinalApproachTraceStatus.Stationary,
                                FinalApproachOutcome.Completed => FinalApproachTraceStatus.Completed,
                                _ => FinalApproachTraceStatus.Moved
                            };
                            if (!traceThis) trace.Status = FinalApproachTraceStatus.StaleRoute;
                            else
                            {
                                trace.CandidateComputed = true;
                                if (candidate.Outcome is not (FinalApproachOutcome.Held or FinalApproachOutcome.Invalid))
                                {
                                    float2 endpoint = candidate.HasSecondWrite ? candidate.LastEndpoint : candidate.FirstEndpoint;
                                    trace.EndpointAvailable = !invalidInput && math.all(math.isfinite(endpoint) &
                                        math.isfinite(candidate.FirstEndpoint) & math.isfinite(requestedStep) &
                                        math.isfinite(candidate.TurnDirection) & math.isfinite(endpoint - trace.Start));
                                    if (trace.EndpointAvailable)
                                    {
                                        trace.RequestedStep = requestedStep;
                                        trace.Endpoint = endpoint;
                                        trace.Displacement = endpoint - trace.Start;
                                        trace.TurnDirection = candidate.TurnDirection;
                                        trace.UsedAlternativeStep = usedAlternative;
                                        trace.RequestedStaticLegal = navigation.Constraint.Allows(trace.Start, trace.Start + requestedStep);
                                        trace.CandidateStaticLegal = navigation.Constraint.Allows(trace.Start, candidate.FirstEndpoint) &&
                                            (!candidate.HasSecondWrite || navigation.Constraint.Allows(candidate.FirstEndpoint, endpoint));
                                    }
                                    else trace.Status = FinalApproachTraceStatus.Invalid;
                                }
                                if (invalidInput) trace.Status = FinalApproachTraceStatus.Invalid;
                            }
                            // Publish the candidate before rotation, position and completion writes.
                            traces[index] = trace;
                        }
#endif
                        if (candidate.Outcome is FinalApproachOutcome.Held or FinalApproachOutcome.Invalid)
                            continue;

                        if (Heavy.Reject(transform.Position.xz,candidate.FirstEndpoint,Diameter) ||
                            (candidate.HasSecondWrite && Heavy.Reject(candidate.FirstEndpoint,candidate.LastEndpoint,Diameter))) continue;
                        if (math.any(candidate.TurnDirection != float2.zero))
                            Turn(ref transform, candidate.TurnDirection);
                        transform.Position.xz = candidate.FirstEndpoint;
                        transforms[index] = transform;
                        if (candidate.Outcome == FinalApproachOutcome.Completed)
                            CompleteMove(chunk, index, hasAvoidance, avoidance, hasArrival, arrival);
                        if (candidate.HasSecondWrite)
                        {
                            transform.Position.xz = candidate.LastEndpoint;
                            transforms[index] = transform;
                        }
#if UNITY_EDITOR
                        if (traceThis)
                        {
                            var trace = traces[index];
                            trace.Committed = true;
                            trace.ActualEndpoint = transforms[index].Position.xz;
                            trace.ActualRotation = transforms[index].Rotation;
                            trace.TargetEnabledAfter = chunk.IsComponentEnabled(ref Targets, index);
                            trace.ArrivalAfter = hasArrival ? arrival[index].Status : default;
                            traces[index] = trace;
                        }
#endif
                        continue;
                    }
                    if (planned.Mode == AvoidanceMove.Steer)
                    {
                        float2 displacement = planned.Velocity * DeltaTime;
                        if (constrained)
                        {
                            displacement = ConstrainSteering(entity, transform.Position.xz, displacement, navigation.Constraint,
                                destination, finalStep, math.max(0f, stats[index].MovementSpeed) * DeltaTime, out _, out _);
                        }
                        if (math.any(displacement != float2.zero))
                        {
                            Turn(ref transform, displacement);
                            if (Heavy.Reject(transform.Position.xz,transform.Position.xz+displacement,Diameter)) continue;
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
                        float2 next = ConstrainedEndpoint(entity, transform.Position.xz, destination, offset, distance,
                            step, navigation.Constraint, finalStep, out _, out _);
                        float2 displacement = next - transform.Position.xz;
                        if (math.any(displacement != float2.zero)) Turn(ref transform, displacement);
                        if (Heavy.Reject(transform.Position.xz,next,Diameter)) continue;
                        transform.Position.xz = next;
                        transforms[index] = transform;
                        if (!finalStep || !next.Equals(destination)) continue;
                    }
                    else if (distance > 0f && step > 0f)
                        Turn(ref transform, offset);

                    if (distance <= step)
                    {
                        if (Heavy.Reject(transform.Position.xz,destination,Diameter)) continue;
                        transform.Position.xz = destination;
                        CompleteMove(chunk, index, hasAvoidance, avoidance, hasArrival, arrival);
                    }
                    else if (step > 0f)
                    {
                        if (Heavy.Reject(transform.Position.xz,transform.Position.xz+offset*(step/distance),Diameter)) continue;
                        transform.Position.xz += offset * (step / distance);
                    }
                    else
                    {
                        continue;
                    }

                    transforms[index] = transform;
                }
            }

            private enum FinalApproachOutcome : byte { Held, Invalid, Stationary, Moved, Completed }

            private struct FinalApproachCandidate
            {
                internal FinalApproachOutcome Outcome;
                internal float2 FirstEndpoint;
                internal float2 LastEndpoint;
                internal float2 TurnDirection;
                internal bool HasSecondWrite;
            }

            // Uses only the current iteration's effective inputs. No candidate survives this iteration.
            private FinalApproachCandidate ComputeFinalApproachCandidate(Entity entity, float2 position,
                float2 destination, NavigationMovementConstraint constraint, float speed, UnitAvoidanceVelocity planned,
                bool finishInPlace, bool useAvoidance, out float2 requestedStep, out bool usedAlternative)
            {
                requestedStep = default;
                usedAlternative = false;
                float step = math.max(0f, speed) * DeltaTime;
                if (planned.Mode == AvoidanceMove.Steer)
                {
                    float2 displacement = ConstrainSteering(entity, position, planned.Velocity * DeltaTime,
                        constraint, destination, true, step, out requestedStep, out usedAlternative);
                    if (!math.any(displacement != float2.zero)) return default;
                    float2 endpoint = position + displacement;
                    return new FinalApproachCandidate
                    {
                        Outcome = endpoint.Equals(position) ? FinalApproachOutcome.Stationary : FinalApproachOutcome.Moved,
                        FirstEndpoint = endpoint,
                        TurnDirection = displacement
                    };
                }

                float2 offset = destination - position;
                float distance = math.length(offset);
                if (!finishInPlace && RequireArrivalSafety && !useAvoidance && distance <= step)
                    return default;
                if (!(step >= 0f) || !math.isfinite(distance))
                    return new FinalApproachCandidate { Outcome = FinalApproachOutcome.Invalid };

                float2 next = ConstrainedEndpoint(entity, position, destination, offset, distance, step, constraint, true,
                    out requestedStep, out usedAlternative);
                float2 applied = next - position;
                var candidate = new FinalApproachCandidate
                {
                    Outcome = next.Equals(position) ? FinalApproachOutcome.Stationary : FinalApproachOutcome.Moved,
                    FirstEndpoint = next,
                    TurnDirection = applied
                };
                if (!next.Equals(destination)) return candidate;
                if (distance <= step)
                {
                    candidate.Outcome = FinalApproachOutcome.Completed;
                    candidate.LastEndpoint = destination;
                }
                else if (step > 0f)
                {
                    // Preserve the original follow-up write when a rounded endpoint reached the
                    // target even though the original distance was larger than the step.
                    candidate.LastEndpoint = next + offset * (step / distance);
                }
                else return candidate;
                candidate.HasSecondWrite = true;
                return candidate;
            }

            private float2 ConstrainSteering(Entity entity, float2 position, float2 displacement,
                NavigationMovementConstraint constraint, float2 destination, bool finalStep, float step,
                out float2 requestedStep, out bool usedAlternative)
            {
                requestedStep = LocalAvoidance.ClampLength(displacement, math.distance(destination, position));
                return LimitNavigationStep(entity, position, requestedStep, constraint, destination, finalStep, step,
                    out usedAlternative);
            }

            private float2 ConstrainedEndpoint(Entity entity, float2 position, float2 destination, float2 offset,
                float distance, float step, NavigationMovementConstraint constraint, bool finalStep,
                out float2 requestedStep, out bool usedAlternative)
            {
                float2 next = distance <= step ? destination : position + offset * (step / distance);
                requestedStep = default;
                usedAlternative = false;
                if (!HasGrid) return position;
                requestedStep = next - position;
                float2 allowed = LimitNavigationStep(entity, position, requestedStep, constraint, destination, finalStep, step,
                    out usedAlternative);
                return allowed.Equals(requestedStep) ? next : position + allowed;
            }

            private void CompleteMove(in ArchetypeChunk chunk, int index, bool hasAvoidance,
                NativeArray<UnitAvoidanceVelocity> avoidance, bool hasArrival, NativeArray<UnitArrivalState> arrival)
            {
                if (hasAvoidance) avoidance[index] = default;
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

            private float2 LimitNavigationStep(Entity entity, float2 position, float2 step,
                NavigationMovementConstraint constraint, float2 destination, bool finalStep, float stepLength,
                out bool usedAlternative)
            {
                usedAlternative = false;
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
                    {
                        usedAlternative = true;
                        return alternative;
                    }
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
