using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
    [UpdateAfter(typeof(UnitMoveCommandSystem))]
    [UpdateBefore(typeof(UnitArrivalSystem))]
    [UpdateBefore(typeof(UnitWaitingProbeSystem))]
    [UpdateBefore(typeof(UnitMovementSystem))]
    internal partial class UnitNavigationSystem : SystemBase
    {
        internal const int RouteSlots = 128;
        private const int NodesPerRoute = 512;
        private const int SubmissionsPerStep = 24;
        private const double RetryLimitSeconds = 8;
        private const float WaypointTolerance = .0125f;

        private struct Pending
        {
            internal Entity Entity;
            internal NavigationRequestToken Token;
            internal uint Reset, Mode, Target;
            internal ulong Command;
            internal long Generation;
            internal int2 Start, Goal;
        }

        private struct Route
        {
            internal Entity Owner;
            internal ulong Version;
        }

        private readonly Dictionary<long, Pending> _pending = new Dictionary<long, Pending>(128);
        private readonly List<long> _cancel = new List<long>(128);
        private readonly Route[] _routes = new Route[RouteSlots];
        private readonly Entity[] _submissionUnits = new Entity[SubmissionsPerStep];
        private readonly long[] _submissionOrder = new long[SubmissionsPerStep];
        private readonly long[] _latency = new long[256];
        private int _submissionCount;
        private long _queueOrder;
        private int _latencyCount;
        private NativeArray<int> _nodes;
        private NavigationPathScheduler _scheduler;
        private NavigationFlowFieldCache _flowCache;
        private bool _flowEnabled;
        private NavigationGrid _grid;
        private bool _enabled, _clearMode;
        private uint _reset;
        private NativeArray<int> _formationPath;
        internal uint ModeVersion { get; private set; }
        internal bool NavigationEnabled => _enabled;
        internal bool FlowEnabled => _flowEnabled;
        internal NavigationFlowFieldCache FlowCache => _flowCache;
        internal bool GridReady => _grid is { AcceptsQueries: true };
        internal NavigationGrid RecoveryGrid => _grid;
        internal long Generation => _grid?.Generation ?? 0;
        internal int PendingCount => _pending.Count;
        internal int Following { get; private set; }
        internal int Arrived { get; private set; }
        internal int Unreachable { get; private set; }
        internal int InvalidEndpoints { get; private set; }
        internal int Backpressure { get; private set; }
        internal int CapacityFailures { get; private set; }
        internal int Invalidated { get; private set; }
        internal int AttachmentFailures { get; private set; }
        internal int Submitted { get; private set; }
        internal long RouteBytes => _nodes.IsCreated ? 4L * _nodes.Length : 0;
        internal long LastLatencyTicks { get; private set; }
        internal int CopyLatencies(long[] destination)
        {
            int count = Math.Min(Math.Min(_latencyCount, _latency.Length), destination.Length);
            Array.Copy(_latency, destination, count);
            return count;
        }
        internal double LastUpdateMilliseconds { get; private set; }

        internal void ConfigureFlowBackend(bool enabled)
        {
            if (_flowEnabled == enabled) return;
            _flowEnabled = enabled;
            _clearMode = true;
            ModeVersion++;
        }

        internal void Configure(bool enabled, NavigationGrid grid)
        {
            if (_enabled == enabled && ReferenceEquals(_grid, grid))
                return;
            if (_enabled != enabled)
            {
                _enabled = enabled;
                _clearMode = true;
                ModeVersion++;
            }
            _grid = grid;
            _scheduler?.SetGrid(enabled ? grid : null);
        }

        internal struct CapacitySnapshot
        {
            internal int Step, Owners, FreeSlots, Reservations, WaitingForPath;
            internal int AdmissionLimited, SchedulerLimited, Queued, Running, ReadyBeforeConsumption, HighWater;
            internal long Copied, Attached, Allocated, Released, Reused, Cancelled, Invalidated;
            internal long Timeouts, AdmissionTimeouts, SchedulerTimeouts, ResultTimeouts, UnknownTimeouts, ResultCapacityFailures;
            internal double ReleasedOccupancySeconds;
            internal long TimedReleases;
        }

        internal bool ObserveCapacity { get; set; }
        internal CapacitySnapshot Capacity => _capacity;
        private CapacitySnapshot _capacity;
        private int _offeredForCapacity;
        private double _observationTime;
        private double[] _observedSince;
        private bool[] _observedAllocation;

        private void RecordRelease(int slot)
        {
            if (!ObserveCapacity || _routes[slot].Owner == Entity.Null) return;
            _capacity.Released++;
            if (_observedAllocation[slot])
            {
                _capacity.ReleasedOccupancySeconds += _observationTime - _observedSince[slot];
                _capacity.TimedReleases++;
                _observedAllocation[slot] = false;
            }
        }

        private int CountFreeSlots()
        {
            int free = 0;
            foreach (var route in _routes)
                if (route.Owner == Entity.Null) free++;
            return free;
        }

        protected override void OnUpdate()
        {
            if (ObserveCapacity)
            {
                _observedSince ??= new double[RouteSlots];
                _observedAllocation ??= new bool[RouteSlots];
                _observationTime = SystemAPI.Time.ElapsedTime;
                _capacity.Step++;
                _capacity.WaitingForPath = _capacity.AdmissionLimited = _capacity.SchedulerLimited = 0;
                _capacity.ReadyBeforeConsumption = 0;
                _offeredForCapacity = 0;
            }
            if (!_enabled && !_clearMode)
            {
                if (_scheduler is { Active: > 0 }) _scheduler.Tick(0, 0, 0);
                _flowCache?.Tick();
                if (ObserveCapacity) SampleCapacity();
                return;
            }

            long begin = Stopwatch.GetTimestamp();
            uint reset = World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0;
            if (_reset != reset || _clearMode)
            {
                _reset = reset;
                if (_scheduler != null)
                {
                    _scheduler.SetGrid(null);
                    if (_enabled) _scheduler.SetGrid(_grid);
                }
                if (ObserveCapacity) _capacity.Cancelled += _pending.Count;
                _pending.Clear();
                _flowCache?.SetGrid(null);
                for (int i = 0; i < _routes.Length; i++)
                {
                    RecordRelease(i);
                    _routes[i].Owner = Entity.Null;
                }
            }
            bool flow = _enabled && _flowEnabled;
            if (flow) _flowCache ??= new NavigationFlowFieldCache();
            _flowCache?.SetGrid(flow && GridReady ? _grid : null);
            if (flow) _flowCache.BeginConsumers();
            if (_enabled && _scheduler == null)
            {
                _nodes = new NativeArray<int>(RouteSlots * NodesPerRoute, Allocator.Persistent);
                _formationPath = new NativeArray<int>(NodesPerRoute, Allocator.Persistent);
                _scheduler = new NavigationPathScheduler(2, 32L * 1024 * 1024, 128, 32, 128);
                _scheduler.SetGrid(_grid);
            }

            ulong fittedCommand = 0;
            float2 adjustment = default;
            _submissionCount = 0;
            double now = SystemAPI.Time.ElapsedTime;
            Following = Arrived = Unreachable = InvalidEndpoints = Backpressure = CapacityFailures = Invalidated = AttachmentFailures = 0;
            foreach (var (state, target, targetEnabled, progress, transform, entity) in
                SystemAPI.Query<RefRW<UnitNavigationState>, RefRW<UnitMoveTarget>, EnabledRefRW<UnitMoveTarget>,
                    RefRW<UnitMovementProgress>, RefRO<LocalTransform>>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState).WithEntityAccess())
            {
                ref var nav = ref state.ValueRW;
                if (_clearMode && nav.ModeVersion != ModeVersion)
                {
                    Drop(ref nav);
                    targetEnabled.ValueRW = false;
                    progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                    nav = default;
                    nav.ModeVersion = ModeVersion;
                }
                if (!_enabled)
                {
                    nav.Active = false;
                    nav.Recovery = default;
                    continue;
                }
                nav.Active = true;
                if (!targetEnabled.ValueRO)
                {
                    if (nav.Status == NavigationMoveStatus.FinalApproach)
                        nav.Status = NavigationMoveStatus.Arrived;
                    Drop(ref nav);
                    if (nav.Status == NavigationMoveStatus.Arrived) Arrived++;
                    continue;
                }

                // Preserve the original layout check on grids above the component-cache budget.
                if (!flow && GridReady && _grid.Size.x * _grid.Size.y > SquadDestinations.MaxCells &&
                    nav.Owner == Entity.Null && nav.Command != 0 &&
                    nav.FormationCount is > 1 and <= MaxFittedSquad)
                {
                    if (fittedCommand != nav.Command)
                    {
                        adjustment = FitFormation(nav);
                        fittedCommand = nav.Command;
                    }
                    if (math.any(adjustment != 0))
                    {
                        target.ValueRW.DestinationXZ += adjustment;
                        if (SystemAPI.HasComponent<UnitArrivalState>(entity))
                            SystemAPI.GetComponentRW<UnitArrivalState>(entity).ValueRW.OriginalSlot = target.ValueRO.DestinationXZ;
                    }
                }
                float2 destination = target.ValueRO.DestinationXZ;
                if (nav.Owner != entity || !nav.Destination.Equals(destination) || (flow && nav.Reset != _reset))
                {
                    Drop(ref nav);
                    nav.Owner = entity;
                    nav.Reset = _reset;
                    nav.Destination = destination;
                    nav.TargetVersion++;
                    nav.Generation = Generation;
                    nav.Status = NavigationMoveStatus.WaitingForPath;
                    nav.RetrySince = now + nav.DepartureDelay;
                    nav.DepartureDelay = 0;
                    nav.QueueOrder = ++_queueOrder;
                    nav.RequestedAt = begin;
                    progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                }

                if (nav.Assignment is DestinationKind.NoSpace or DestinationKind.InvalidStart)
                {
                    nav.Status = nav.Assignment == DestinationKind.NoSpace
                        ? NavigationMoveStatus.Unreachable : NavigationMoveStatus.AttachmentFailed;
                    if (nav.Status == NavigationMoveStatus.Unreachable) Unreachable++;
                    else AttachmentFailures++;
                    continue;
                }

                if (nav.Generation != Generation || _grid is not { AcceptsQueries: true })
                {
                    if (ObserveCapacity && nav.Status != NavigationMoveStatus.Invalidated) _capacity.Invalidated++;
                    Drop(ref nav);
                    nav.Status = NavigationMoveStatus.Invalidated;
                    Invalidated++;
                    continue;
                }

                float2 position = transform.ValueRO.Position.xz;
                if (flow)
                {
                    int2 previous = nav.Flow.To;
                    bool hadSegment = nav.Flow.HasSegment;
                    FollowFlow(ref nav, position, entity);
                    if (nav.CanMove) Following++;
                    if (nav.Status == NavigationMoveStatus.Unreachable) Unreachable++;
                    if (nav.Status == NavigationMoveStatus.InvalidEndpoint) InvalidEndpoints++;
                    if (nav.Status == NavigationMoveStatus.Backpressure) Backpressure++;
                    if (nav.Status == NavigationMoveStatus.AttachmentFailed) AttachmentFailures++;
                    if (nav.CanMove && (!hadSegment || !previous.Equals(nav.Flow.To)))
                        progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                    continue;
                }
                if (nav.Count != 0)
                {
                    if (nav.Recovery.OwnsSteering && OwnsRoute(nav))
                    {
                        Following++;
                        continue;
                    }
                    int oldCursor = nav.Cursor;
                    if (!Follow(ref nav, position))
                    {
                        Drop(ref nav);
                        if (nav.Status != NavigationMoveStatus.AttachmentFailed)
                        {
                            if (ObserveCapacity && nav.Status != NavigationMoveStatus.Invalidated) _capacity.Invalidated++;
                            nav.Status = NavigationMoveStatus.Invalidated;
                        }
                    }
                    else
                    {
                        Following++;
                        if (oldCursor != nav.Cursor)
                            progress.ValueRW = UnitArrivalSystem.ResetProgress(progress.ValueRO);
                    }
                }
                else if (nav.Status is NavigationMoveStatus.WaitingForPath or NavigationMoveStatus.Backpressure)
                {
                    if (now - nav.RetrySince > RetryLimitSeconds)
                    {
                        if (ObserveCapacity)
                        {
                            _capacity.Timeouts++;
                            if (_pending.TryGetValue(nav.RequestId, out var request))
                            {
                                if (_scheduler.IsQueued(request.Token)) _capacity.SchedulerTimeouts++;
                                else _capacity.ResultTimeouts++;
                            }
                            else if (CountFreeSlots() <= _pending.Count) _capacity.AdmissionTimeouts++;
                            else _capacity.UnknownTimeouts++;
                        }
                        Drop(ref nav);
                        nav.Status = NavigationMoveStatus.CapacityExceeded;
                    }
                    else if (nav.RequestId == 0 && now >= nav.RetrySince)
                    {
                        nav.Status = NavigationMoveStatus.Backpressure;
                        if (ObserveCapacity) _offeredForCapacity++;
                        Offer(entity, nav.QueueOrder);
                    }
                }

                if (ObserveCapacity && nav.Status == NavigationMoveStatus.WaitingForPath) _capacity.WaitingForPath++;
                if (nav.Status == NavigationMoveStatus.Unreachable) Unreachable++;
                if (nav.Status == NavigationMoveStatus.InvalidEndpoint) InvalidEndpoints++;
                if (nav.Status == NavigationMoveStatus.Backpressure) Backpressure++;
                if (nav.Status == NavigationMoveStatus.CapacityExceeded) CapacityFailures++;
                if (nav.Status == NavigationMoveStatus.Invalidated) Invalidated++;
                if (nav.Status == NavigationMoveStatus.AttachmentFailed) AttachmentFailures++;
            }
            _clearMode = false;
            if (flow)
            {
                _flowCache.EndConsumers();
                DispatchFlow();
            }
            _flowCache?.Tick();
            if (_scheduler != null)
            {
                Sweep();
                if (!flow) Dispatch();
                _scheduler.Tick(8, 24, 4096);
                if (World.GetExistingSystemManaged<UnitMoveCommandSystem>() is { PreparingFormation: true } commands)
                    commands.AddFormationSchedulerCost(_scheduler.SchedulingTicks + _scheduler.CollectionTicks);
                if (ObserveCapacity) _capacity.ReadyBeforeConsumption = _scheduler.ReadyForConsumption;
                Collect();
            }
            if (ObserveCapacity) SampleCapacity();
            LastUpdateMilliseconds = (Stopwatch.GetTimestamp() - begin) * 1000d / Stopwatch.Frequency;
        }

        private void SampleCapacity()
        {
            _capacity.FreeSlots = CountFreeSlots();
            _capacity.Owners = RouteSlots - _capacity.FreeSlots;
            _capacity.Reservations = _pending.Count;
            _capacity.Queued = _scheduler?.Queued ?? 0;
            _capacity.Running = _scheduler?.Active ?? 0;
            _capacity.HighWater = Math.Max(_capacity.HighWater, _capacity.Owners);
        }

        private void DispatchFlow()
        {
            for (int i = 0; i < _submissionCount; i++)
            {
                Entity entity = _submissionUnits[i];
                var nav = EntityManager.GetComponentData<UnitNavigationState>(entity);
                if (!_grid.TryWorldToCell(nav.Destination, out var goal) ||
                    !_grid.TryGetNode(goal, out var destination) || !destination.Walkable)
                {
                    nav.Status = NavigationMoveStatus.InvalidEndpoint;
                }
                else
                {
                    var status = _flowCache.Acquire(goal, out nav.Flow.Field);
                    nav.Status = status switch
                    {
                        FlowFieldStatus.Capacity => NavigationMoveStatus.Backpressure,
                        FlowFieldStatus.Failed => NavigationMoveStatus.Unreachable,
                        _ => NavigationMoveStatus.WaitingForPath
                    };
                }
                EntityManager.SetComponentData(entity, nav);
            }
        }

        private void FollowFlow(ref UnitNavigationState nav, float2 position, Entity entity)
        {
            if (nav.Status is NavigationMoveStatus.Unreachable or NavigationMoveStatus.InvalidEndpoint)
            {
                nav.Flow = default;
                return;
            }
            var status = _flowCache.TryGetReady(nav.Flow.Field, out var view);
            if (status == FlowFieldStatus.Invalidated)
            {
                nav.Flow = default;
                nav.Constraint = default;
                nav.Status = NavigationMoveStatus.Backpressure;
                Offer(entity, nav.QueueOrder);
                return;
            }

            _flowCache.Keep(nav.Flow.Field);
            if (status != FlowFieldStatus.Ready)
            {
                nav.Status = status == FlowFieldStatus.Failed ? NavigationMoveStatus.Unreachable : NavigationMoveStatus.WaitingForPath;
                return;
            }

            nav.Status = NavigationMoveStatus.AttachmentFailed;
            if (!_grid.TryWorldToCell(position, out var cell)) return;
            var sample = view.Query(cell, out var next, out _);
            if (sample == NavigationFlowState.Unreachable)
            {
                nav.Status = NavigationMoveStatus.Unreachable;
                return;
            }
            if (sample is not (NavigationFlowState.Direction or NavigationFlowState.Goal)) return;
            if (!nav.Flow.HasSegment || !nav.Flow.From.Equals(cell) || !nav.Flow.To.Equals(next))
            {
                nav.Flow.From = cell;
                nav.Flow.To = next;
                nav.Flow.HasSegment = true;
                nav.Constraint = NavigationMovementConstraint.Create(_grid, cell, next);
            }
            _grid.TryWorldToCell(nav.Destination, out var goal);
            if (next.Equals(goal) && nav.Constraint.Allows(position, nav.Destination))
            {
                nav.Steering = nav.Destination;
                nav.Status = NavigationMoveStatus.FinalApproach;
                return;
            }

            float2 steering = _grid.Center(next);
            if (nav.Constraint.Allows(position, steering) &&
                (!next.Equals(goal) || !steering.Equals(nav.Destination)))
            {
                nav.Steering = steering;
                nav.Status = NavigationMoveStatus.Following;
                return;
            }

            float2 center = _grid.Center(cell);
            if (!cell.Equals(goal) && !position.Equals(center) && nav.Constraint.Allows(position, center))
            {
                nav.Steering = center;
                nav.Status = NavigationMoveStatus.Attaching;
            }
        }

        private void Offer(Entity entity, long order)
        {
            int index = math.min(_submissionCount, SubmissionsPerStep - 1);
            if (_submissionCount == SubmissionsPerStep && order >= _submissionOrder[index]) return;
            while (index != 0 && _submissionOrder[index - 1] > order)
            {
                _submissionOrder[index] = _submissionOrder[index - 1];
                _submissionUnits[index] = _submissionUnits[index - 1];
                index--;
            }
            _submissionOrder[index] = order;
            _submissionUnits[index] = entity;
            _submissionCount = math.min(_submissionCount + 1, SubmissionsPerStep);
        }

        private void Dispatch()
        {
            int free = CountFreeSlots();
            int considered = 0;
            // Each outstanding query can publish at most one complete route.
            free -= _pending.Count;
            for (int i = 0; i < _submissionCount && free > 0; i++)
            {
                Entity unit = _submissionUnits[i];
                var nav = EntityManager.GetComponentData<UnitNavigationState>(unit);
                Submit(ref nav, unit, EntityManager.GetComponentData<LocalTransform>(unit).Position.xz);
                considered++;
                if (nav.RequestId != 0) free--;
                EntityManager.SetComponentData(unit, nav);
            }
            if (ObserveCapacity && free <= 0) _capacity.AdmissionLimited = _offeredForCapacity - considered;
        }

        private void Submit(ref UnitNavigationState nav, Entity entity, float2 position)
        {
            if (!_grid.TryWorldToCell(position, out var start) ||
                !_grid.TryGetNode(start, out var source) || !source.Walkable)
            {
                nav.Status = NavigationMoveStatus.AttachmentFailed;
                return;
            }
            if (!_grid.TryWorldToCell(nav.Destination, out var goal) ||
                !_grid.TryGetNode(goal, out var destination) || !destination.Walkable)
            {
                nav.Status = NavigationMoveStatus.InvalidEndpoint;
                return;
            }
            if (_scheduler.Submit(start, goal, out var token) != NavigationSubmit.Accepted)
            {
                if (ObserveCapacity) _capacity.SchedulerLimited++;
                nav.Status = NavigationMoveStatus.Backpressure;
                return;
            }
            nav.RequestId = token.Id;
            nav.Status = NavigationMoveStatus.WaitingForPath;
            _pending.Add(token.Id, new Pending { Entity = entity, Token = token, Reset = _reset, Mode = ModeVersion,
                Command = nav.Command, Target = nav.TargetVersion, Generation = Generation, Start = start, Goal = goal });
            Submitted++;
        }

        private bool Current(long id, Pending pending, out UnitNavigationState nav)
        {
            nav = default;
            if (!_enabled || _grid is not { AcceptsQueries: true } || pending.Generation != Generation ||
                pending.Reset != _reset || pending.Mode != ModeVersion ||
                !EntityManager.HasComponent<UnitNavigationState>(pending.Entity) ||
                !EntityManager.HasComponent<UnitMoveTarget>(pending.Entity) ||
                !EntityManager.IsComponentEnabled<UnitMoveTarget>(pending.Entity))
                return false;
            nav = EntityManager.GetComponentData<UnitNavigationState>(pending.Entity);
            return nav.Owner == pending.Entity && nav.Active && nav.Reset == pending.Reset && nav.ModeVersion == pending.Mode &&
                nav.RequestId == id && nav.Command == pending.Command && nav.TargetVersion == pending.Target &&
                nav.Generation == pending.Generation &&
                nav.Destination.Equals(EntityManager.GetComponentData<UnitMoveTarget>(pending.Entity).DestinationXZ);
        }

        private void Sweep()
        {
            _cancel.Clear();
            foreach (var pair in _pending)
                if (!Current(pair.Key, pair.Value, out _))
                {
                    _scheduler.Cancel(pair.Value.Token);
                    if (ObserveCapacity) _capacity.Cancelled++;
                    _cancel.Add(pair.Key);
                }
            foreach (long id in _cancel) _pending.Remove(id);
            for (int i = 0; i < _routes.Length; i++)
            {
                Entity owner = _routes[i].Owner;
                if (owner == Entity.Null) continue;
                if (!EntityManager.HasComponent<UnitNavigationState>(owner))
                {
                    RecordRelease(i);
                    _routes[i].Owner = Entity.Null;
                    continue;
                }
                var nav = EntityManager.GetComponentData<UnitNavigationState>(owner);
                if (nav.Count <= 0 || nav.Slot != i || nav.SlotVersion != _routes[i].Version)
                {
                    RecordRelease(i);
                    _routes[i].Owner = Entity.Null;
                }
            }
        }

        internal bool TryFormationCells(float2 start, float2 goal, out int2 from, out int2 to)
        {
            from = to = default;
            return GridReady && _grid.TryWorldToCell(start, out from) && _grid.TryWorldToCell(goal, out to) &&
                _grid.TryGetNode(from, out var first) && first.Walkable &&
                _grid.TryGetNode(to, out var last) && last.Walkable;
        }

        internal bool TryEstimateFormation(int index, int2 start, int2 goal, out NavigationRequestToken token)
        {
            token = default;
            return _enabled && GridReady && _scheduler != null && _pending.Count == 0 &&
                _scheduler.Submit(start, goal, out token, -1 - index) == NavigationSubmit.Accepted;
        }

        internal void CancelFormationEstimate(NavigationRequestToken token) => _scheduler?.Cancel(token);

        private void Collect()
        {
            while (_scheduler.TryTake(out var result))
            {
                long id = result.Handle.Request.Id;
                try
                {
                    if (result.Tag < 0)
                    {
                        long collectionStart = Stopwatch.GetTimestamp();
                        var commands = World.GetExistingSystemManaged<UnitMoveCommandSystem>();
                        int side = 0;
                        if (commands != null && commands.AcceptsFormationResult(-1 - result.Tag, result.Handle.Request) &&
                            result.Status == NavigationCompletionStatus.SearchFinished && result.Path.Status == NavigationPathStatus.Success &&
                            result.Path.PathCount is > 1 and <= NodesPerRoute && _scheduler.CopyPath(result.Handle, _formationPath))
                        {
                            float line = commands.FormationAnalysisLine;
                            for (int i = 1; i < result.Path.PathCount; i++)
                            {
                                float2 a = _grid.Center(Cell(_formationPath[i - 1]));
                                float2 b = _grid.Center(Cell(_formationPath[i]));
                                if ((a.y >= line) == (b.y >= line)) continue;
                                if (side != 0) { side = 0; break; }
                                float x = math.lerp(a.x, b.x, (line - a.y) / (b.y - a.y));
                                if (!commands.IsFormationExit(x)) break;
                                side = x < commands.FormationAnalysisSplitX ? -1 : 1;
                            }
                        }
                        commands?.RecordFormationResult(-1 - result.Tag, result.Handle.Request, side);
                        commands?.AddFormationCollectionCost(collectionStart);
                        continue;
                    }
                    if (!_pending.Remove(id, out var pending)) continue;
                    if (!result.Handle.Request.Equals(pending.Token) || !Current(id, pending, out var nav))
                    {
                        if (ObserveCapacity) _capacity.Invalidated++;
                        continue;
                    }
                    nav.RequestId = 0;
                    LastLatencyTicks = Stopwatch.GetTimestamp() - nav.RequestedAt;
                    _latency[_latencyCount++ % _latency.Length] = LastLatencyTicks;
                    int count = result.Path.PathCount;
                    if (result.Status != NavigationCompletionStatus.SearchFinished || count > NodesPerRoute)
                    {
                        if (ObserveCapacity) _capacity.ResultCapacityFailures++;
                        nav.Status = NavigationMoveStatus.CapacityExceeded;
                    }
                    else if (result.Path.Status == NavigationPathStatus.InvalidStart ||
                             result.Path.Status == NavigationPathStatus.InvalidDestination)
                        nav.Status = NavigationMoveStatus.InvalidEndpoint;
                    else if (result.Path.Status == NavigationPathStatus.Unreachable)
                        nav.Status = NavigationMoveStatus.Unreachable;
                    else if (result.Path.Status != NavigationPathStatus.Success || count <= 0)
                        nav.Status = NavigationMoveStatus.Invalidated;
                    else
                        Publish(ref nav, pending, result, count);
                    EntityManager.SetComponentData(pending.Entity, nav);
                }
                finally { _scheduler.Release(result.Handle); }
            }
        }

        private void Publish(ref UnitNavigationState nav, Pending pending, NavigationScheduledResult result, int count)
        {
            int slot = 0;
            while (slot < _routes.Length && _routes[slot].Owner != Entity.Null) slot++;
            if (slot == _routes.Length)
            {
                nav.Status = NavigationMoveStatus.Backpressure;
                return;
            }
            bool copied = _scheduler.CopyPath(result.Handle, _nodes.GetSubArray(slot * NodesPerRoute, NodesPerRoute));
            if (ObserveCapacity && copied) _capacity.Copied++;
            if (!copied ||
                math.any(Cell(_nodes[slot * NodesPerRoute]) != pending.Start) ||
                math.any(Cell(_nodes[slot * NodesPerRoute + count - 1]) != pending.Goal))
            {
                nav.Status = NavigationMoveStatus.Invalidated;
                return;
            }
            if (ObserveCapacity)
            {
                _capacity.Allocated++;
                _capacity.Attached++;
                if (_routes[slot].Version != 0) _capacity.Reused++;
                _observedSince[slot] = _observationTime;
                _observedAllocation[slot] = true;
            }
            _routes[slot].Owner = pending.Entity;
            nav.SlotVersion = checked(++_routes[slot].Version);
            nav.Count = count;
            nav.Cursor = 0;
            nav.Slot = slot;
            // The following system pass supplies the validated steering corridor before moving.
            nav.Status = NavigationMoveStatus.WaitingForPath;
        }

        private int2 Cell(int index) => new int2(index % _grid.Size.x, index / _grid.Size.x);

        internal bool OwnsRoute(UnitNavigationState nav) =>
            GridReady && nav.Active && nav.Generation == Generation && nav.Reset == _reset &&
            nav.ModeVersion == ModeVersion && nav.Count > 0 && (uint)nav.Slot < (uint)_routes.Length &&
            _routes[nav.Slot].Owner == nav.Owner && _routes[nav.Slot].Version == nav.SlotVersion;

        internal bool TryGetRouteCell(UnitNavigationState nav, int cursor, out int2 cell)
        {
            cell = default;
            if ((uint)cursor >= (uint)nav.Count || !OwnsRoute(nav))
                return false;
            cell = Cell(_nodes[nav.Slot * NodesPerRoute + cursor]);
            return true;
        }

        internal bool CommitRecoveryJoin(ref UnitNavigationState nav, int cursor, float2 position)
        {
            if (!nav.Recovery.OwnsSteering || cursor <= nav.Cursor ||
                !TryGetRouteCell(nav, cursor, out var from) ||
                !TryGetRouteCell(nav, cursor + 1, out var to))
                return false;

            var joined = nav;
            joined.Recovery = default;
            joined.Cursor = cursor;
            joined.Constraint = NavigationMovementConstraint.CreateLocal(_grid, from, to);
            bool final = cursor + 2 == joined.Count;
            joined.Steering = final ? joined.Destination : _grid.Center(to);
            joined.Status = final ? NavigationMoveStatus.FinalApproach : NavigationMoveStatus.Following;
            if (!joined.Constraint.Allows(position, joined.Steering))
                return false;
            nav = joined;
            return true;
        }

        private bool Follow(ref UnitNavigationState nav, float2 position)
        {
            if (_routes[nav.Slot].Owner != nav.Owner || _routes[nav.Slot].Version != nav.SlotVersion)
                return false;
            int offset = nav.Slot * NodesPerRoute;
            int startingCursor = nav.Cursor;
            int2 from = Cell(_nodes[offset + nav.Cursor]);
            if (nav.Status is NavigationMoveStatus.WaitingForPath or NavigationMoveStatus.Attaching)
            {
                var entry = NavigationMovementConstraint.Create(_grid, from, from);
                float2 center = _grid.Center(from);
                int2 next = nav.Count > 1 ? Cell(_nodes[offset + 1]) : from;
                float2 firstTarget = nav.Count > 1 ? _grid.Center(next) : nav.Destination;
                var firstSegment = NavigationMovementConstraint.Create(_grid, from, next);
                if (!entry.Allows(position, center))
                {
                    nav.Status = NavigationMoveStatus.AttachmentFailed;
                    return false;
                }

                // The path certifies the center-to-center edge. An off-center unit may cross
                // the diagonal through a different side, so verify its actual segment first.
                if (!firstSegment.Allows(position, firstTarget))
                {
                    if (!firstSegment.Allows(center, firstTarget))
                    {
                        nav.Status = NavigationMoveStatus.AttachmentFailed;
                        return false;
                    }
                    nav.Constraint = entry;
                    nav.Steering = center;
                    nav.Status = NavigationMoveStatus.Attaching;
                    return true;
                }
            }
            if (nav.Status == NavigationMoveStatus.FinalApproach && nav.Cursor + 2 == nav.Count)
                return nav.Constraint.Allows(position, position);

            while (nav.Cursor + 1 < nav.Count)
            {
                int2 next = Cell(_nodes[offset + nav.Cursor + 1]);
                float2 center = _grid.Center(next);
                if (nav.Cursor + 2 == nav.Count)
                {
                    var finalSegment = NavigationMovementConstraint.CreateLocal(_grid, from, next);
                    // A final slot at the last node center must never be visited as an
                    // ordinary waypoint, which would bypass arrival occupancy checks.
                    if (finalSegment.Allows(position, nav.Destination))
                    {
                        nav.Constraint = finalSegment;
                        nav.Steering = nav.Destination;
                        nav.Status = NavigationMoveStatus.FinalApproach;
                        return true;
                    }
                }
                bool enteredWaypoint = false;
                if (nav.Cursor + 2 < nav.Count && _grid.TryWorldToCell(position, out var positionCell) &&
                    positionCell.Equals(next))
                {
                    int2 successor = Cell(_nodes[offset + nav.Cursor + 2]);
                    // Cross the routed cell before handing off. The new continuous segment
                    // must be legal from the actual pose, including the next turn.
                    var handoff = NavigationMovementConstraint.Create(_grid, next, successor);
                    enteredWaypoint = handoff.Allows(position, _grid.Center(successor));
                }
                if (enteredWaypoint || math.all(from == next) ||
                    math.distancesq(position, center) <= WaypointTolerance * WaypointTolerance)
                {
                    nav.Cursor++;
                    from = next;
                    continue;
                }
                if (nav.Status != NavigationMoveStatus.Following || nav.Cursor != startingCursor)
                {
                    nav.Constraint = NavigationMovementConstraint.CreateLocal(_grid, from, next);
                }

                // On a straight edge retain the lateral coordinate until entering the next
                // cell. Converge to its center only when the following turn needs that pose.
                nav.Steering = center;
                if (_grid.TryWorldToCell(position, out var currentCell) && currentCell.Equals(from))
                {
                    int2 edge = next - from;
                    float2 laneTarget = center;
                    if (edge.x == 0) laneTarget.x = position.x;
                    if (edge.y == 0) laneTarget.y = position.y;
                    if (nav.Constraint.Allows(position, laneTarget)) nav.Steering = laneTarget;
                }
                nav.Status = NavigationMoveStatus.Following;
                return nav.Constraint.Allows(position, position);
            }
            if (nav.Status != NavigationMoveStatus.FinalApproach)
            {
                nav.Constraint = NavigationMovementConstraint.CreateLocal(_grid, from, from);
                nav.Steering = nav.Destination;
            }
            nav.Status = NavigationMoveStatus.FinalApproach;
            return nav.Constraint.Allows(position, nav.Destination);
        }

        private void Drop(ref UnitNavigationState nav)
        {
            if (nav.RequestId != 0 && _pending.Remove(nav.RequestId, out var pending))
            {
                _scheduler.Cancel(pending.Token);
                if (ObserveCapacity) _capacity.Cancelled++;
            }
            if (nav.Count != 0 && _routes[nav.Slot].Owner == nav.Owner && _routes[nav.Slot].Version == nav.SlotVersion)
            {
                RecordRelease(nav.Slot);
                _routes[nav.Slot].Owner = Entity.Null;
            }
            nav.Count = 0;
            nav.Recovery = default;
            nav.RequestId = 0;
            nav.Constraint = default;
            nav.Flow = default;
        }

        protected override void OnDestroy()
        {
            _wallSearch?.Dispose();
            _wallGrid?.Dispose();
            _scheduler?.Dispose();
            _flowCache?.Dispose();
            if (_nodes.IsCreated) _nodes.Dispose();
            if (_formationPath.IsCreated) _formationPath.Dispose();
        }
    }
}
