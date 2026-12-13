using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace ProjectLegion.Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(UnitNavigationSystem))]
    [UpdateAfter(typeof(UnitSpatialGridSystem))]
    [UpdateBefore(typeof(UnitArrivalSystem))]
    [UpdateBefore(typeof(UnitWaitingProbeSystem))]
    [UpdateBefore(typeof(UnitMovementSystem))]
    internal partial class UnitNavigationRecoverySystem : SystemBase
    {
        internal const float StepLimit = .05f;
        private const float SegmentTolerance = .001f;
        private const float ProgressTolerance = .002f;
        private const double Timeout = 5;
        private const double DetourTimeout = 9;
        private const double ProgressTimeout = .65;
        private const double RetryDelay = .5;
        private const double FinalCooldown = 2;
        private const double FinalReevaluationInterval = 4;
        private const double FinalAttemptWindow = 8;
        private const float FinalSiteCellSize = .20f;
        private const float FinalProbeImprovement = .02f;
        private const int QueueCapacity = 32;
        private const int Workers = 2;
        private static readonly ProfilerMarker UpdateMarker = new ProfilerMarker("RTS.Recovery.Update");

        private static readonly float[] Biases = { 0f, .55f, 1f };
        private static readonly float[] Lengths = { .35f, .55f, .75f, .95f };
        private readonly Request[] _waiting = new Request[QueueCapacity];
        private readonly Request[] _running = new Request[Workers];
        private readonly NavigationLocalDetourSearch.Workspace[] _workspaces =
            new NavigationLocalDetourSearch.Workspace[Workers];
        private readonly FixedList512Bytes<float2>[] _paths =
            new FixedList512Bytes<float2>[UnitNavigationSystem.RouteSlots];
        private readonly FinalAttemptHistory[] _finalAttempts = new FinalAttemptHistory[UnitNavigationSystem.RouteSlots];
        private readonly Entity[] _activeFinalUnits = new Entity[UnitNavigationSystem.RouteSlots];
        private int _activeFinalCount, _readyFinalHandoffs;
        private int _waitingCount;
        internal bool HasActiveFinalRecovery => _activeFinalCount != 0;
        internal bool HasReadyFinalHandoff => _readyFinalHandoffs != 0;
        internal int FinalTargetCancellations { get; private set; }
        private ulong _sequence;

        internal int SearchesStarted { get; private set; }
        internal int SearchesFound { get; private set; }
        internal int NoReattachCount { get; private set; }
        internal int BudgetExceededCount { get; private set; }
        internal int CooldownCount { get; private set; }
        internal int RetryCount { get; private set; }
        internal int QueueFullCount { get; private set; }
        internal int QueuePeak { get; private set; }
        internal int LastExpanded { get; private set; }
        internal bool FinalApproachEnabled { get; set; }
        internal bool ConservativeSnapshotRecaptureEnabled { get; set; }
        internal int FinalHandoffs { get; private set; }
        internal int FinalPathStarts { get; private set; }
        internal int FinalBlocked { get; private set; }
        internal int FinalRejected { get; private set; }
        internal int FinalNormalReleases { get; private set; }
        internal int DiscardedResults { get; private set; }
        internal int WaitingCount => _waitingCount;
        internal long NativePayloadBytes
        {
            get
            {
                int allocated = 0;
                foreach (var workspace in _workspaces)
                    if (workspace != null) allocated++;
                return allocated * NavigationLocalDetourSearch.Workspace.PayloadBytes;
            }
        }

        private struct FinalAttemptHistory
        {
            internal Entity Owner, Blocker;
            internal ulong SlotVersion;
            internal uint TargetVersion;
            internal double PreviousDispatch, LastDispatch, RetryAt, ReevaluateAt;
            internal bool Failed;
            internal float2 Position;
            internal int2 Region;
            internal float UsableStep;
        }

        internal int FinalQueued { get; private set; }
        internal int FinalDispatched { get; private set; }
        internal int FinalRepeated { get; private set; }
        internal int FollowingQueued { get; private set; }
        internal Action<NavigationRecoveryGoal, double> QueueWaitObserved { get; set; }
        internal Action<NavigationRecoveryGoal, LocalDetourOutcome> SearchResultObserved { get; set; }

        internal enum ObservedPhase { Started, Found, Failed, Discarded, Accepted, AttachmentRejected, Reattached }

        internal struct RecoveryEvent
        {
            internal ObservedPhase Phase;
            internal LocalDetourOutcome Outcome;
            internal Entity Entity;
            internal ulong Unit, Request, Command;
            internal uint Target;
            internal long Grid;
            internal int Expanded;
            internal double QueueSeconds;
        }

        internal bool ObserveRecovery { get; set; }
        internal Action<RecoveryEvent> RecoveryObserved { get; set; }
        internal long ObservedFailures { get; private set; }
        internal long ObservedAcceptances { get; private set; }
        internal long ObservedReattachments { get; private set; }

        private void Observe(ObservedPhase phase, Request request, LocalDetourOutcome outcome = default,
            int expanded = -1, double queueSeconds = double.NaN)
        {
            var observer = RecoveryObserved;
            if (observer == null) return;
            observer(new RecoveryEvent
            {
                Phase = phase, Outcome = outcome, Entity = request.Unit, Request = request.Id,
                Unit = request.ObservedUnitId != 0 ? request.ObservedUnitId : ReadObservedUnitId(request.Unit),
                Command = request.Command, Target = request.Target, Grid = request.Grid,
                Expanded = expanded, QueueSeconds = queueSeconds
            });
        }

        private ulong ReadObservedUnitId(Entity entity) => EntityManager.HasComponent<UnitId>(entity)
            ? EntityManager.GetComponentData<UnitId>(entity).Value : 0;

        private struct Request
        {
            internal Entity Unit;
            internal ulong Id, Command, SlotVersion, ObservedUnitId;
            internal uint Target, Reset, Mode;
            internal long Grid;
            internal int Cursor, Slot;
            internal NavigationRecoveryGoal Endpoint;
            internal double QueuedAt;
        }

        protected override void OnUpdate()
        {
            using var marker = UpdateMarker.Auto();
            _activeFinalCount = _readyFinalHandoffs = 0;
            var navigation = World.GetExistingSystemManaged<UnitNavigationSystem>();
            var detector = World.GetExistingSystemManaged<UnitStuckDetectionSystem>();
            var spatial = World.GetExistingSystemManaged<UnitSpatialGridSystem>();
            if (navigation is not { NavigationEnabled: true, GridReady: true })
            {
                _waitingCount = 0;
                Collect(navigation, default, false, 0, 0);
                return;
            }

            bool wallSearchUsed = false;
            bool ready = detector is { Monitoring: true } && spatial is { Enabled: true };
            var snapshot = ready ? spatial.GetSnapshot() : default;
            float diameter = 2f * (World.GetExistingSystemManaged<UnitMovementSystem>()?.CollisionRadius ??
                LocalAvoidanceSettings.Default.CollisionRadius);
            double now = SystemAPI.Time.ElapsedTime;
            Collect(navigation, snapshot, ready, now, diameter);
            if (ready)
                RemoveInvalidRequests(navigation);
            else
                _waitingCount = 0;
            foreach (var (navRef, progress, transform, entity) in
                SystemAPI.Query<RefRW<UnitNavigationState>, RefRW<UnitMovementProgress>, RefRO<LocalTransform>>()
                    .WithAll<UnitMoveTarget>().WithEntityAccess())
            {
                ref var nav = ref navRef.ValueRW;
                bool final = nav.Final && (FinalApproachEnabled || nav.Recovery.OwnsSteering);
                if ((!final && nav.Status != NavigationMoveStatus.Following) || !navigation.OwnsRoute(nav))
                {
                    nav.Recovery = default;
                    continue;
                }

                ref var recovery = ref nav.Recovery;
                if (final && recovery.OwnsSteering)
                    _activeFinalUnits[_activeFinalCount++] = entity;
                if (final && !FinalApproachEnabled && recovery.Phase is NavigationRecoveryPhase.Queued or NavigationRecoveryPhase.Searching)
                    Pause(ref recovery, LocalDetourOutcome.PathBlocked, recovery.Occupancy, now);
                if (!ready)
                {
                    if (recovery.OwnsSteering && recovery.Outcome != LocalDetourOutcome.SnapshotUnavailable)
                        Pause(ref recovery, LocalDetourOutcome.SnapshotUnavailable, 0, now);
                    continue;
                }

                if (!recovery.OwnsSteering)
                {
                    var observation = progress.ValueRO;
                    if (observation.Epoch != detector.Epoch ||
                        observation.State == UnitMovementState.Moving && observation.FailedWindows == 0)
                    {
                        recovery.ProbeBaseline = observation.ProbeCount;
                        continue;
                    }
                    if (now < recovery.RetryAt || !StuckProbe.IsWaiting(observation, detector.Epoch) ||
                        unchecked(observation.ProbeCount - recovery.ProbeBaseline) < 2u)
                        continue;
                }

                // The transform is the preceding frame's final Overlap Apply position.
                // The spatial snapshot is built from that same pose before this frame's movement.
                snapshot.Build.Complete();
                float2 position = transform.ValueRO.Position.xz;
                if (recovery.Holding)
                {
                    if (TryResume(navigation, ref nav, snapshot.Grid, entity, position, diameter))
                    {
                        if (final) FinalNormalReleases++;
                        progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                        nav.Recovery.ProbeBaseline = progress.ValueRO.ProbeCount;
                        continue;
                    }
                    if (final)
                    {
                        if (FinalApproachEnabled && recovery.Phase == NavigationRecoveryPhase.Cooldown)
                            TryEnqueueFinal(ref nav, snapshot.Grid, entity, position, diameter, now);
                        continue;
                    }
                    if (recovery.Phase == NavigationRecoveryPhase.Cooldown && now >= recovery.RetryAt)
                    {
                        if (!wallSearchUsed && !nav.WallSearchAttempted &&
                            recovery.Outcome is LocalDetourOutcome.NoReattach or LocalDetourOutcome.NoFeasiblePath or LocalDetourOutcome.BudgetExceeded)
                        {
                            wallSearchUsed = navigation.TryWallRoute(ref nav, snapshot.Grid, position, diameter);
                            if (wallSearchUsed && !nav.Recovery.Holding)
                            {
                                progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                                continue;
                            }
                        }
                        ulong occupancy = OccupancySignature(snapshot.Grid, entity, position, diameter);
                        if (occupancy != recovery.Occupancy ||
                            recovery.Outcome == LocalDetourOutcome.QueueFull && _waitingCount < QueueCapacity ||
                            recovery.Outcome == LocalDetourOutcome.WorkerBusy && !HasRunning(entity))
                        {
                            RetryCount++;
                            Enqueue(ref nav, entity, occupancy, now);
                        }
                    }
                    continue;
                }
                if (recovery.Phase == NavigationRecoveryPhase.Detour)
                {
                    if (final && !FinalApproachEnabled)
                        Pause(ref recovery, LocalDetourOutcome.PathBlocked, recovery.Occupancy, now);
                    else
                        AdvanceDetour(navigation, ref nav, progress, snapshot.Grid, entity, position, diameter, now);
                    continue;
                }
                if (recovery.OwnsSteering)
                {
                    if ((!EntityManager.Exists(recovery.Blocker) ||
                        (SystemAPI.HasComponent<LocalTransform>(recovery.Blocker) &&
                        math.distancesq(SystemAPI.GetComponent<LocalTransform>(recovery.Blocker).Position.xz,
                            recovery.BlockerPosition) >= .01f)) &&
                        SegmentClear(snapshot.Grid, entity, nav.Constraint, position, nav.Steering, diameter))
                    {
                        recovery = new UnitNavigationRecoveryState { ProbeBaseline = progress.ValueRO.ProbeCount };
                        progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                        continue;
                    }

                    float distance = math.distance(position, recovery.Target);
                    if (distance <= SegmentTolerance)
                    {
                        if (recovery.Segment == 1)
                        {
                            recovery.Segment = 2;
                            recovery.BestDistance = math.distance(position, recovery.Exit);
                            recovery.LastProgressAt = now;
                        }
                        else if (TryJoin(navigation, nav, snapshot.Grid, entity, position, diameter, out int join) &&
                            navigation.CommitRecoveryJoin(ref nav, join, position))
                        {
                            nav.Recovery.ProbeBaseline = progress.ValueRO.ProbeCount;
                            progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                            continue;
                        }
                    }
                    else if (distance < recovery.BestDistance - ProgressTolerance)
                    {
                        recovery.BestDistance = distance;
                        recovery.LastProgressAt = now;
                    }

                    if (now - recovery.StartedAt >= Timeout || now - recovery.LastProgressAt >= ProgressTimeout)
                        Enqueue(ref nav, entity, OccupancySignature(snapshot.Grid, entity, position, diameter), now);
                    continue;
                }

                if (final)
                {
                    if (FinalApproachEnabled &&
                        math.distancesq(position, nav.Destination) <= math.square(NavigationLocalDetourSearch.OccupancyRadius) &&
                        EntityManager.HasComponent<UnitArrivalState>(entity) &&
                        nav.Destination.Equals(EntityManager.GetComponentData<UnitArrivalState>(entity).OriginalSlot) &&
                        snapshot.Grid.IsUnitPositionClear(entity, nav.Destination, diameter) &&
                        !SegmentClear(snapshot.Grid, entity, nav.Constraint, position, nav.Destination, diameter))
                        TryEnqueueFinal(ref nav, snapshot.Grid, entity, position, diameter, now);
                    continue;
                }
                if (FindBlocker(snapshot.Grid, entity, position, nav.Steering, diameter, out var blocker) &&
                    TryManeuver(navigation, nav, snapshot.Grid, entity, position, blocker.PositionXZ, diameter,
                        out float2 pivot, out float2 exit))
                {
                    recovery = new UnitNavigationRecoveryState
                    {
                        Segment = 1, Pivot = pivot, Exit = exit, StartedAt = now, LastProgressAt = now,
                        Blocker = blocker.Entity, BlockerPosition = blocker.PositionXZ,
                        ProbeBaseline = recovery.ProbeBaseline,
                        BestDistance = math.distance(position, pivot)
                    };
                }
                else if (SegmentClear(snapshot.Grid, entity, nav.Constraint, position, nav.Steering, diameter))
                {
                    progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                    recovery.ProbeBaseline = progress.ValueRO.ProbeCount;
                }
                else
                    Enqueue(ref nav, entity, OccupancySignature(snapshot.Grid, entity, position, diameter), now);
            }
            if (ready)
                Schedule(navigation, snapshot, diameter, now);
        }

        // Called by Arrival after its target writes are visible and before Movement runs.
        internal void ResolveFinalApproachAfterArrival()
        {
            var navigation = World.GetExistingSystemManaged<UnitNavigationSystem>();
            for (int index = 0; index < _activeFinalCount; index++)
            {
                Entity unit = _activeFinalUnits[index];
                if (!EntityManager.Exists(unit)) continue;
                var nav = EntityManager.GetComponentData<UnitNavigationState>(unit);
                if (!nav.Final || !nav.Recovery.OwnsSteering) continue;

                bool current = navigation != null && navigation.OwnsRoute(nav) &&
                    EntityManager.IsComponentEnabled<UnitMoveTarget>(unit) &&
                    nav.Destination.Equals(EntityManager.GetComponentData<UnitMoveTarget>(unit).DestinationXZ);
                if (!current)
                {
                    nav.Recovery = default;
                    EntityManager.SetComponentData(unit, nav);
                    FinalTargetCancellations++;
                    continue;
                }
                if (!nav.Recovery.FinalHandoffReady) continue;

                var progress = UnitArrivalSystem.ResetProgress(EntityManager.GetComponentData<UnitMovementProgress>(unit));
                nav.Recovery = new UnitNavigationRecoveryState { ProbeBaseline = progress.ProbeCount };
                EntityManager.SetComponentData(unit, nav);
                EntityManager.SetComponentData(unit, progress);
                FinalHandoffs++;
            }
            _readyFinalHandoffs = 0;
        }

        private bool TryResume(UnitNavigationSystem navigation, ref UnitNavigationState nav, SpatialGrid grid,
            Entity unit, float2 position, float diameter)
        {
            if (SegmentClear(grid, unit, nav.Constraint, position, nav.Steering, diameter))
            {
                nav.Recovery = default;
                return true;
            }
            return !nav.Final && nav.Recovery.UsesLocalConstraint && TryJoin(navigation, nav, grid, unit, position, diameter,
                out int join) && navigation.CommitRecoveryJoin(ref nav, join, position);
        }

        private void AdvanceDetour(UnitNavigationSystem navigation, ref UnitNavigationState nav,
            RefRW<UnitMovementProgress> progress, SpatialGrid grid, Entity unit, float2 position, float diameter, double now)
        {
            ref var recovery = ref nav.Recovery;
            ref var path = ref _paths[nav.Slot];
            float distance = math.distance(position, recovery.Exit);
            if (distance <= SegmentTolerance)
            {
                if (recovery.Segment == path.Length)
                {
                    if (nav.Status == NavigationMoveStatus.FinalApproach)
                    {
                        if (math.distancesq(position, nav.Destination) > 1e-6f &&
                            SegmentClear(grid, unit, nav.Constraint, position, nav.Destination, diameter))
                        {
                            recovery.FinalHandoffReady = true;
                            _readyFinalHandoffs++;
                        }
                        else
                        {
                            FinalRejected++;
                            PauseFinal(ref nav, LocalDetourOutcome.NoReattach, grid, unit, position, diameter, now);
                        }
                        return;
                    }
                    ulong requestId = recovery.Request;
                    if (TryJoin(navigation, nav, grid, unit, position, diameter, out int join) &&
                        navigation.CommitRecoveryJoin(ref nav, join, position))
                    {
                        if (ObserveRecovery) ObservedReattachments++;
                        Observe(ObservedPhase.Reattached, new Request
                        {
                            Unit = unit, Id = requestId, Command = nav.Command,
                            Target = nav.TargetVersion, Grid = nav.Generation
                        });
                        progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                        nav.Recovery.ProbeBaseline = progress.ValueRO.ProbeCount;
                        return;
                    }
                    Pause(ref recovery, LocalDetourOutcome.NoReattach,
                        OccupancySignature(grid, unit, position, diameter), now);
                    return;
                }
                recovery.Exit = path[recovery.Segment++];
                distance = math.distance(position, recovery.Exit);
                recovery.BestDistance = distance;
                recovery.LastProgressAt = now;
            }
            else if (distance < recovery.BestDistance - ProgressTolerance)
            {
                recovery.BestDistance = distance;
                recovery.LastProgressAt = now;
            }

            if (nav.Final && now - recovery.StartedAt < DetourTimeout &&
                TrySegmentConstraint(navigation.RecoveryGrid, position, recovery.Exit, out var finalSegment))
            {
                recovery.LocalConstraint = finalSegment;
                if (!SegmentClear(grid, unit, finalSegment, position, recovery.Exit, diameter))
                {
                    if (!recovery.WaitForDetourClearance) FinalBlocked++;
                    recovery.WaitForDetourClearance = true;
                    return;
                }
                if (recovery.WaitForDetourClearance)
                {
                    recovery.WaitForDetourClearance = false;
                    recovery.LastProgressAt = now;
                }
            }

            if (now - recovery.StartedAt >= DetourTimeout || now - recovery.LastProgressAt >= ProgressTimeout ||
                !TrySegmentConstraint(navigation.RecoveryGrid, position, recovery.Exit, out var constraint))
            {
                if (nav.Final)
                {
                    FinalBlocked++;
                    PauseFinal(ref nav, LocalDetourOutcome.PathBlocked, grid, unit, position, diameter, now);
                }
                else
                    Pause(ref recovery, LocalDetourOutcome.PathBlocked,
                        OccupancySignature(grid, unit, position, diameter), now);
                return;
            }
            recovery.LocalConstraint = constraint;
        }

        private static bool TrySegmentConstraint(NavigationGrid graph, float2 from, float2 to,
            out NavigationMovementConstraint constraint)
        {
            constraint = default;
            if (!graph.TryWorldToCell(from, out var a) || !graph.TryWorldToCell(to, out var b))
                return false;
            constraint = NavigationMovementConstraint.Create(graph, a, b);
            return constraint.Allows(from, to);
        }

        private void Pause(ref UnitNavigationRecoveryState recovery, LocalDetourOutcome outcome,
            ulong occupancy, double now)
        {
            recovery.Phase = NavigationRecoveryPhase.Cooldown;
            recovery.Segment = 0;
            recovery.Outcome = outcome;
            recovery.Occupancy = occupancy;
            recovery.RetryAt = now + RetryDelay;
            CooldownCount++;
        }

        private ref FinalAttemptHistory FinalHistory(UnitNavigationState nav)
        {
            ref var record = ref _finalAttempts[nav.Slot];
            if (record.Owner != nav.Owner || record.SlotVersion != nav.SlotVersion ||
                record.TargetVersion != nav.TargetVersion)
            {
                record = new FinalAttemptHistory
                {
                    Owner = nav.Owner, SlotVersion = nav.SlotVersion, TargetVersion = nav.TargetVersion,
                    PreviousDispatch = double.NegativeInfinity, LastDispatch = double.NegativeInfinity
                };
            }
            return ref record;
        }

        private void PauseFinal(ref UnitNavigationState nav, LocalDetourOutcome outcome, SpatialGrid grid,
            Entity unit, float2 position, float diameter, double now)
        {
            ref var history = ref FinalHistory(nav);
            ReadFinalSite(nav, grid, unit, position, diameter, out history.Blocker, out history.UsableStep);
            history.Position = position;
            history.Region = (int2)math.floor(position / FinalSiteCellSize);
            history.RetryAt = now + FinalCooldown;
            history.ReevaluateAt = now + FinalReevaluationInterval;
            history.Failed = true;
            Pause(ref nav.Recovery, outcome, 0, now);
        }

        private static void ReadFinalSite(UnitNavigationState nav, SpatialGrid grid, Entity entity,
            float2 position, float diameter, out Entity blocker, out float usable)
        {
            blocker = FindBlocker(grid, entity, position, nav.Destination, diameter, out var entry)
                ? entry.Entity : Entity.Null;
            float2 probe = LocalAvoidance.ClampLength(nav.Destination - position, FinalSiteCellSize);
            usable = math.length(nav.Constraint.LimitStep(grid, entity, position, probe, diameter));
        }

        private bool HasFinalSearch()
        {
            for (int i = 0; i < _waitingCount; i++)
                if (_waiting[i].Endpoint == NavigationRecoveryGoal.FinalApproachHandoff) return true;
            foreach (var request in _running)
                if (request.Unit != Entity.Null && request.Endpoint == NavigationRecoveryGoal.FinalApproachHandoff)
                    return true;
            return false;
        }

        private void TryEnqueueFinal(ref UnitNavigationState nav, SpatialGrid grid, Entity entity,
            float2 position, float diameter, double now)
        {
            if (_waitingCount != 0 || HasFinalSearch() || HasRunning(entity) ||
                !grid.IsUnitPositionClear(entity, nav.Destination, diameter) ||
                math.distancesq(position, nav.Destination) > math.square(NavigationLocalDetourSearch.OccupancyRadius))
                return;

            ref var history = ref FinalHistory(nav);
            if (now < history.RetryAt || now - history.PreviousDispatch < FinalAttemptWindow)
                return;
            if (history.Failed && now < history.ReevaluateAt)
            {
                ReadFinalSite(nav, grid, entity, position, diameter, out var blocker, out float usable);
                bool displaced = !((int2)math.floor(position / FinalSiteCellSize)).Equals(history.Region) &&
                    math.distancesq(position, history.Position) >= math.square(FinalSiteCellSize);
                if (blocker == history.Blocker && (!displaced || usable < history.UsableStep + FinalProbeImprovement))
                    return;
            }
            Enqueue(ref nav, entity, 0, now);
            FinalQueued++;
        }

        private void Enqueue(ref UnitNavigationState nav, Entity entity, ulong occupancy, double now)
        {
            ref var recovery = ref nav.Recovery;
            if (HasRunning(entity))
            {
                Pause(ref recovery, LocalDetourOutcome.WorkerBusy, occupancy, now);
                return;
            }
            if (_waitingCount == QueueCapacity)
            {
                QueueFullCount++;
                Pause(ref recovery, LocalDetourOutcome.QueueFull, occupancy, now);
                return;
            }
            recovery.Phase = NavigationRecoveryPhase.Queued;
            recovery.Outcome = LocalDetourOutcome.None;
            recovery.Segment = 0;
            recovery.Occupancy = occupancy;
            recovery.Request = ++_sequence;
            _waiting[_waitingCount++] = new Request
            {
                Unit = entity, Id = recovery.Request, Command = nav.Command, SlotVersion = nav.SlotVersion,
                Target = nav.TargetVersion, Reset = nav.Reset, Mode = nav.ModeVersion,
                Grid = nav.Generation, Cursor = nav.Cursor, Slot = nav.Slot,
                Endpoint = nav.Final ? NavigationRecoveryGoal.FinalApproachHandoff : NavigationRecoveryGoal.GlobalRouteReattach,
                QueuedAt = now
            };
            if (!nav.Final) FollowingQueued++;
            QueuePeak = math.max(QueuePeak, _waitingCount);
        }

        private bool HasRunning(Entity entity)
        {
            foreach (var request in _running)
                if (request.Unit == entity)
                    return true;
            return false;
        }

        private bool TryCurrent(UnitNavigationSystem navigation, Request request, NavigationRecoveryPhase phase,
            out UnitNavigationState nav)
        {
            nav = default;
            if (request.Unit == Entity.Null || !EntityManager.Exists(request.Unit) ||
                !EntityManager.HasComponent<UnitNavigationState>(request.Unit) ||
                !EntityManager.HasComponent<LocalTransform>(request.Unit) ||
                !EntityManager.HasComponent<UnitMoveTarget>(request.Unit) ||
                !EntityManager.IsComponentEnabled<UnitMoveTarget>(request.Unit))
                return false;
            nav = EntityManager.GetComponentData<UnitNavigationState>(request.Unit);
            var expected = request.Endpoint == NavigationRecoveryGoal.FinalApproachHandoff
                ? NavigationMoveStatus.FinalApproach : NavigationMoveStatus.Following;
            return (request.Endpoint == NavigationRecoveryGoal.GlobalRouteReattach || FinalApproachEnabled) &&
                nav.Status == expected && nav.Owner == request.Unit &&
                nav.Recovery.Phase == phase && nav.Recovery.Request == request.Id &&
                nav.Command == request.Command && nav.TargetVersion == request.Target && nav.Reset == request.Reset &&
                nav.ModeVersion == request.Mode && nav.Generation == request.Grid && nav.Cursor == request.Cursor &&
                nav.Slot == request.Slot && nav.SlotVersion == request.SlotVersion &&
                nav.Destination.Equals(EntityManager.GetComponentData<UnitMoveTarget>(request.Unit).DestinationXZ) &&
                navigation.OwnsRoute(nav);
        }

        private void RemoveInvalidRequests(UnitNavigationSystem navigation)
        {
            int live = 0;
            for (int index = 0; index < _waitingCount; index++)
                if (TryCurrent(navigation, _waiting[index], NavigationRecoveryPhase.Queued, out _))
                    _waiting[live++] = _waiting[index];
            _waitingCount = live;
        }

        private void Schedule(UnitNavigationSystem navigation, UnitSpatialGridSystem.Snapshot snapshot, float diameter, double now)
        {
            for (int index = 0; index < Workers && _waitingCount > 0; index++)
            {
                if (_running[index].Unit != Entity.Null)
                    continue;
                int oldestFollowing = 0;
                while (oldestFollowing < _waitingCount &&
                    _waiting[oldestFollowing].Endpoint != NavigationRecoveryGoal.GlobalRouteReattach)
                    oldestFollowing++;
                int next = oldestFollowing < _waitingCount ? oldestFollowing : 0;
                Request request = _waiting[next];
                _waitingCount--;
                Array.Copy(_waiting, next + 1, _waiting, next, _waitingCount - next);
                if (!TryCurrent(navigation, request, NavigationRecoveryPhase.Queued, out var nav))
                {
                    index--;
                    continue;
                }
                var route = new FixedList128Bytes<int2>();
                int end = math.min(nav.Count - 1, nav.Cursor + NavigationLocalDetourSearch.RouteLookAhead);
                for (int cursor = nav.Cursor; cursor <= end; cursor++)
                    if (navigation.TryGetRouteCell(nav, cursor, out var cell))
                        route.Add(cell);
                float2 position = EntityManager.GetComponentData<LocalTransform>(request.Unit).Position.xz;
                _workspaces[index] ??= new NavigationLocalDetourSearch.Workspace();
                _workspaces[index].Schedule(navigation.RecoveryGrid, snapshot, request.Unit, position,
                    diameter, route, nav.Destination, end + 1 == nav.Count, request.Endpoint, nav.Constraint,
                    ConservativeSnapshotRecaptureEnabled);
                if (RecoveryObserved != null) request.ObservedUnitId = ReadObservedUnitId(request.Unit);
                _running[index] = request;
                nav.Recovery.Phase = NavigationRecoveryPhase.Searching;
                EntityManager.SetComponentData(request.Unit, nav);
                SearchesStarted++;
                Observe(ObservedPhase.Started, request, queueSeconds: now - request.QueuedAt);
                QueueWaitObserved?.Invoke(request.Endpoint, now - request.QueuedAt);
                if (nav.Final)
                {
                    ref var history = ref FinalHistory(nav);
                    history.PreviousDispatch = history.LastDispatch;
                    history.LastDispatch = now;
                    FinalDispatched++;
                    if (history.Failed) FinalRepeated++;
                }
            }
        }

        private void Collect(UnitNavigationSystem navigation, UnitSpatialGridSystem.Snapshot snapshot,
            bool ready, double now, float diameter)
        {
            for (int index = 0; index < Workers; index++)
            {
                Request request = _running[index];
                if (request.Unit == Entity.Null || !_workspaces[index].IsCompleted)
                    continue;
                var result = _workspaces[index].Collect();
                _running[index] = default;
                if (!ready || !TryCurrent(navigation, request, NavigationRecoveryPhase.Searching, out var nav))
                {
                    DiscardedResults++;
                    Observe(ObservedPhase.Discarded, request, result.Outcome, result.Expanded);
                    continue;
                }
                LastExpanded = result.Expanded;
                if (result.Outcome != LocalDetourOutcome.Found)
                {
                    if (ObserveRecovery) ObservedFailures++;
                    Observe(ObservedPhase.Failed, request, result.Outcome, result.Expanded);
                }
                SearchResultObserved?.Invoke(request.Endpoint, result.Outcome);
                snapshot.Build.Complete();
                float2 position = EntityManager.GetComponentData<LocalTransform>(request.Unit).Position.xz;
                if (result.Outcome == LocalDetourOutcome.Found)
                {
                    SearchesFound++;
                    Observe(ObservedPhase.Found, request, result.Outcome, result.Expanded);
                    float2 first = result.Path[0];
                    if (TrySegmentConstraint(navigation.RecoveryGrid, position, first, out var constraint) &&
                        SegmentClear(snapshot.Grid, request.Unit, constraint, position, first, diameter))
                    {
                        if (ObserveRecovery) ObservedAcceptances++;
                        Observe(ObservedPhase.Accepted, request, result.Outcome, result.Expanded);
                        if (nav.Final) FinalPathStarts++;
                        _paths[nav.Slot] = result.Path;
                        nav.Recovery.Phase = NavigationRecoveryPhase.Detour;
                        nav.Recovery.Outcome = LocalDetourOutcome.Found;
                        nav.Recovery.WaitForDetourClearance = false;
                        nav.Recovery.Segment = 1;
                        nav.Recovery.Exit = first;
                        nav.Recovery.LocalConstraint = constraint;
                        nav.Recovery.UsesLocalConstraint = true;
                        nav.Recovery.StartedAt = nav.Recovery.LastProgressAt = now;
                        nav.Recovery.BestDistance = math.distance(position, first);
                        EntityManager.SetComponentData(request.Unit, nav);
                        continue;
                    }
                    if (nav.Final) FinalRejected++;
                    result.Outcome = LocalDetourOutcome.PathBlocked;
                    Observe(ObservedPhase.AttachmentRejected, request, result.Outcome, result.Expanded);
                }
                if (result.Outcome == LocalDetourOutcome.NoReattach) NoReattachCount++;
                if (result.Outcome == LocalDetourOutcome.BudgetExceeded) BudgetExceededCount++;
                if (nav.Final)
                    PauseFinal(ref nav, result.Outcome, snapshot.Grid, request.Unit, position, diameter, now);
                else
                    Pause(ref nav.Recovery, result.Outcome, nav.Recovery.Occupancy, now);
                EntityManager.SetComponentData(request.Unit, nav);
            }
        }

        private static ulong OccupancySignature(SpatialGrid grid, Entity unit, float2 position, float diameter)
        {
            ulong hash = 0;
            if (!grid.TryQuery(position, NavigationLocalDetourSearch.OccupancyRadius + diameter, unit, out var neighbors))
                return hash;
            while (neighbors.MoveNext(out var neighbor))
            {
                int2 quantized = (int2)math.round(neighbor.PositionXZ * 10f);
                hash += math.hash(new int4(neighbor.Entity.Index, neighbor.Entity.Version, quantized.x, quantized.y));
            }
            return hash;
        }

        protected override void OnDestroy()
        {
            RecoveryObserved = null;
            foreach (var workspace in _workspaces)
                workspace?.Dispose();
        }

        private static bool TryManeuver(UnitNavigationSystem navigation, UnitNavigationState nav, SpatialGrid grid,
            Entity entity, float2 position, float2 blocker, float diameter, out float2 pivot, out float2 exit)
        {
            pivot = exit = default;
            var graph = navigation.RecoveryGrid;
            if (!navigation.TryGetRouteCell(nav, nav.Cursor, out var from) ||
                !navigation.TryGetRouteCell(nav, nav.Cursor + 1, out var to))
                return false;

            float2 forward = math.normalizesafe(nav.Steering - position);
            float2 lateral = new float2(forward.y, -forward.x);
            float2 away = math.normalizesafe(position - blocker);
            float2 routeForward = math.normalizesafe(graph.Center(to) - graph.Center(from));
            float best = float.PositiveInfinity;
            for (int side = -1; side <= 1; side += 2)
            foreach (float bias in Biases)
            foreach (float length in Lengths)
            {
                float2 turn = position + math.normalizesafe(lateral * side + away * bias) * length;
                if (!SegmentClear(grid, entity, nav.Constraint, position, turn, diameter))
                    continue;

                for (int index = nav.Cursor + 1; index <= nav.Cursor + 2; index++)
                {
                    if (!navigation.TryGetRouteCell(nav, index, out var cell))
                        break;

                    for (int x = -2; x <= 2; x++)
                    for (int z = -2; z <= 2; z++)
                    {
                        float2 end = graph.Center(cell) + new float2(x, z) * graph.CellSize * .19f;
                        float cost = length + math.distance(turn, end);
                        if (cost >= best || math.distancesq(end, nav.Destination) <= 1e-6f ||
                            math.dot(end - blocker, routeForward) < .15f ||
                            !SegmentClear(grid, entity, nav.Constraint, turn, end, diameter) ||
                            !TryJoin(navigation, nav, grid, entity, end, diameter, out _))
                            continue;

                        best = cost;
                        pivot = turn;
                        exit = end;
                    }
                }
            }

            return math.isfinite(best);
        }

        private static bool TryJoin(UnitNavigationSystem navigation, UnitNavigationState nav, SpatialGrid grid,
            Entity entity, float2 position, float diameter, out int cursor)
        {
            var graph = navigation.RecoveryGrid;
            cursor = -1;
            if (!graph.TryWorldToCell(position, out var cell))
                return false;

            for (int index = math.min(nav.Cursor + 6, nav.Count - 2); index > nav.Cursor; index--)
            {
                if (!navigation.TryGetRouteCell(nav, index, out var from) ||
                    !navigation.TryGetRouteCell(nav, index + 1, out var to) ||
                    (!cell.Equals(from) && !cell.Equals(to)))
                    continue;

                var constraint = NavigationMovementConstraint.CreateLocal(graph, from, to);
                float2 aim = index + 2 == nav.Count ? nav.Destination : graph.Center(to);
                float2 step = LocalAvoidance.ClampLength(aim - position, StepLimit);
                if (constraint.Allows(position, aim) && (math.lengthsq(step) < 1e-9f ||
                    math.lengthsq(constraint.LimitStep(grid, entity, position, step, diameter)) >= .000025f))
                {
                    cursor = index;
                    return true;
                }
            }

            return false;
        }

        private static bool SegmentClear(SpatialGrid grid, Entity entity, NavigationMovementConstraint constraint,
            float2 from, float2 to, float diameter)
        {
            if (!constraint.Allows(from, to) || !StuckProbe.PathIsClear(grid, entity, from, to - from, diameter))
                return false;

            for (int i = 0; i < 48 && math.distancesq(from, to) >= 1e-9f; i++)
            {
                float2 step = constraint.LimitStep(grid, entity, from,
                    LocalAvoidance.ClampLength(to - from, StepLimit), diameter);
                if (math.lengthsq(step) < 1e-9f)
                    break;
                from += step;
            }

            return math.distancesq(from, to) < 1e-8f;
        }

        private static bool FindBlocker(SpatialGrid grid, Entity entity, float2 position, float2 steering,
            float diameter, out SpatialGridEntry blocker)
        {
            blocker = default;
            float2 step = LocalAvoidance.ClampLength(steering - position, .2f);
            if (!grid.TryQuery(position, diameter + 2f * math.length(step), entity, out var neighbors))
                return false;

            double fraction = 1;
            while (neighbors.MoveNext(out var neighbor))
            {
                double2 offset = (double2)position - neighbor.PositionXZ;
                double distance = math.length(offset);
                if (distance <= 0)
                    continue;
                double approach = -math.dot(offset, (double2)step) / distance;
                if (approach <= 0)
                    continue;
                double limit = math.max(0, distance - diameter) / (2 * approach);
                if (limit >= fraction)
                    continue;
                fraction = limit;
                blocker = neighbor;
            }

            return fraction < 1;
        }
    }
}
