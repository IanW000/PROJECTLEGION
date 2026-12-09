using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed class RtsUnitNavigationRecoveryTests
    {
        [Test]
        public void SortedSimulationRunsRecoveryBeforeSteeringConsumersAndObservesOverlapLast()
        {
            using var world = new World(nameof(RtsUnitNavigationRecoveryTests));
            var group = world.GetOrCreateSystemManaged<SimulationSystemGroup>();
            var spatial = world.GetOrCreateSystemManaged<UnitSpatialGridSystem>();
            var navigation = world.GetOrCreateSystemManaged<UnitNavigationSystem>();
            var recovery = world.GetOrCreateSystemManaged<UnitNavigationRecoverySystem>();
            var arrival = world.GetOrCreateSystemManaged<UnitArrivalSystem>();
            var waiting = world.GetOrCreateSystemManaged<UnitWaitingProbeSystem>();
            var movement = world.GetOrCreateSystemManaged<UnitMovementSystem>();
            var overlap = world.GetOrCreateSystemManaged<UnitOverlapResolutionSystem>();
            var stuck = world.GetOrCreateSystemManaged<UnitStuckDetectionSystem>();
            group.AddSystemToUpdateList(stuck);
            group.AddSystemToUpdateList(overlap);
            group.AddSystemToUpdateList(movement);
            group.AddSystemToUpdateList(waiting);
            group.AddSystemToUpdateList(arrival);
            group.AddSystemToUpdateList(recovery);
            group.AddSystemToUpdateList(navigation);
            group.AddSystemToUpdateList(spatial);
            group.SortSystems();

            using var order = group.GetAllSystems();
            SystemHandle expected = recovery.SystemHandle;
            int recoveryIndex = -1;
            int navigationIndex = -1;
            int spatialIndex = -1;
            for (int index = 0; index < order.Length; index++)
            {
                if (order[index].Equals(expected))
                    recoveryIndex = index;
                if (order[index].Equals(navigation.SystemHandle))
                    navigationIndex = index;
                if (order[index].Equals(spatial.SystemHandle))
                    spatialIndex = index;
            }

            Assert.That(navigationIndex, Is.GreaterThanOrEqualTo(0).And.LessThan(recoveryIndex));
            Assert.That(spatialIndex, Is.GreaterThanOrEqualTo(0).And.LessThan(recoveryIndex));
            var downstream = new[]
            {
                arrival.SystemHandle, waiting.SystemHandle, movement.SystemHandle, overlap.SystemHandle,
                stuck.SystemHandle
            };
            Assert.That(order.Length, Is.EqualTo(recoveryIndex + 1 + downstream.Length));
            for (int index = 0; index < downstream.Length; index++)
                Assert.That(order[recoveryIndex + 1 + index], Is.EqualTo(downstream[index]));
        }

        [Test]
        public void FullQueueAdmitsOldestAndRetriesOverflowWithinFrameAndMemoryBudgets()
        {
            using var rig = new RecoveryRig(40);
            rig.Trigger();
            Assert.That(rig.Recovery.QueuePeak, Is.EqualTo(32));
            Assert.That(rig.Recovery.SearchesStarted, Is.EqualTo(2));
            Assert.That(rig.Recovery.WaitingCount, Is.EqualTo(30));
            Assert.That(rig.Recovery.QueueFullCount, Is.EqualTo(8));
            var queued = rig.Units.Where(unit => rig.State(unit).Recovery.Phase == NavigationRecoveryPhase.Queued)
                .OrderBy(unit => rig.State(unit).Recovery.Request).ToArray();
            long payload = rig.Recovery.NativePayloadBytes;
            Assert.That(payload, Is.EqualTo(2 * NavigationLocalDetourSearch.Workspace.PayloadBytes));

            rig.WaitUntil(() => rig.Recovery.SearchesStarted > 2);
            Assert.That(rig.State(queued[0]).Recovery.Phase, Is.Not.EqualTo(NavigationRecoveryPhase.Queued));
            rig.WaitUntil(() => rig.Recovery.SearchesStarted == rig.Units.Length && rig.Recovery.WaitingCount == 0);
            Assert.That(rig.Recovery.RetryCount, Is.GreaterThanOrEqualTo(8));
            long steadyAllocation = 0;
            for (int frame = 0; frame < 120; frame++)
            {
                rig.Step();
                if (frame >= 20)
                    steadyAllocation += rig.LastUpdateBytes;
            }
            Assert.That(rig.Recovery.SearchesStarted, Is.EqualTo(rig.Units.Length));
            Assert.That(rig.Recovery.NativePayloadBytes, Is.EqualTo(payload));
            TestContext.WriteLine($"F2_QUEUE,{rig.Recovery.QueuePeak},{rig.Recovery.QueueFullCount}," +
                $"{rig.Recovery.SearchesStarted},{rig.Recovery.RetryCount},{payload},{steadyAllocation}");
        }

        [TestCase("Replacement")]
        [TestCase("Target")]
        [TestCase("Destroyed")]
        [TestCase("Toggle")]
        [TestCase("Grid")]
        [TestCase("Reset")]
        public void InFlightResultCannotPublishAfterLifecycleChange(string change)
        {
            using var rig = new RecoveryRig(1);
            Entity unit = rig.Units[0];
            rig.Trigger();
            var previous = rig.State(unit);
            Assert.That(previous.Recovery.Phase, Is.EqualTo(NavigationRecoveryPhase.Searching));
            switch (change)
            {
                case "Replacement":
                    rig.Manager.SetComponentEnabled<UnitSelected>(unit, true);
                    rig.Commands.IssueMove(new float2(8.5f, .5f));
                    break;
                case "Target":
                    rig.Manager.SetComponentData(unit, new UnitMoveTarget { DestinationXZ = new float2(8.5f, .5f) });
                    break;
                case "Destroyed":
                    rig.Manager.DestroyEntity(unit);
                    break;
                case "Toggle":
                    rig.Navigation.Configure(false, null);
                    break;
                case "Grid":
                    rig.Grid.GateQueries();
                    break;
                case "Reset":
                    rig.RequestReset(unit);
                    break;
            }
            rig.WaitUntil(() => rig.Recovery.DiscardedResults == 1);
            Assert.That(rig.Recovery.SearchesFound, Is.Zero);
            if (change == "Destroyed" || change == "Reset")
            {
                Assert.That(rig.Manager.Exists(unit), Is.False);
                return;
            }
            var state = rig.State(unit);
            Assert.That(state.Recovery.OwnsSteering, Is.False);
            if (change == "Replacement" || change == "Target")
            {
                rig.WaitUntil(() => rig.State(unit).Status == NavigationMoveStatus.Following);
                state = rig.State(unit);
                Assert.That(state.Destination, Is.EqualTo(new float2(8.5f, .5f)));
                Assert.That(state.Slot, Is.EqualTo(previous.Slot));
                Assert.That(state.SlotVersion, Is.GreaterThan(previous.SlotVersion));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ObservedSearchDiscardMatchesControl(bool diagnostic)
        {
            using var rig = new RecoveryRig(1);
            var buffer = diagnostic ? new GameplayBenchmarkRunner.RecoveryEventBuffer(4) : null;
            rig.Recovery.ObserveRecovery = true;
            if (diagnostic)
                rig.Recovery.RecoveryObserved = entry => buffer.Add(new GameplayBenchmarkRunner.RecoverySample { Event = entry });
            var unit = rig.Units[0];
            rig.Trigger();
            ulong id = rig.State(unit).Recovery.Request;
            rig.Manager.DestroyEntity(unit);
            rig.WaitUntil(() => rig.Recovery.DiscardedResults == 1);
            Assert.That(rig.Recovery.SearchesStarted, Is.EqualTo(1));
            Assert.That(rig.Recovery.SearchesFound, Is.Zero);
            Assert.That(rig.Recovery.ObservedFailures, Is.Zero);
            Assert.That(rig.Recovery.ObservedAcceptances, Is.Zero);
            if (!diagnostic) return;
            Assert.That(buffer.Count, Is.EqualTo(2));
            Assert.That(buffer.Samples[0].Event.Phase, Is.EqualTo(UnitNavigationRecoverySystem.ObservedPhase.Started));
            Assert.That(buffer.Samples[1].Event.Phase, Is.EqualTo(UnitNavigationRecoverySystem.ObservedPhase.Discarded));
            Assert.That(buffer.Samples[0].Event.Request, Is.EqualTo(id));
            Assert.That(buffer.Samples[1].Event.Request, Is.EqualTo(id));
            Assert.That(buffer.Samples[1].Event.Entity, Is.EqualTo(unit));
        }

        [Test]
        public void ObservedBlockedCorridorReportsConsumedSearchFailure()
        {
            using var rig = new RecoveryRig(1);
            var buffer = new GameplayBenchmarkRunner.RecoveryEventBuffer(8);
            rig.Recovery.ObserveRecovery = true;
            rig.Recovery.RecoveryObserved = entry => buffer.Add(new GameplayBenchmarkRunner.RecoverySample { Event = entry });

            Entity unit = rig.Units[0];
            rig.Trigger();
            var state = rig.State(unit);
            rig.WaitUntil(() => rig.Recovery.ObservedFailures == 1);

            Assert.That(rig.Recovery.SearchesStarted, Is.EqualTo(1));
            Assert.That(rig.Recovery.SearchesFound, Is.Zero);
            Assert.That(rig.Recovery.DiscardedResults, Is.Zero);
            Assert.That(rig.Recovery.ObservedAcceptances, Is.Zero);
            Assert.That(rig.Recovery.ObservedReattachments, Is.Zero);
            Assert.That(buffer.Count, Is.EqualTo(2));
            var start = buffer.Samples[0].Event;
            var failure = buffer.Samples[1].Event;
            Assert.That(start.Phase, Is.EqualTo(UnitNavigationRecoverySystem.ObservedPhase.Started));
            Assert.That(failure.Phase, Is.EqualTo(UnitNavigationRecoverySystem.ObservedPhase.Failed));
            Assert.That(failure.Outcome,
                Is.EqualTo(LocalDetourOutcome.NoReattach).Or.EqualTo(LocalDetourOutcome.NoFeasiblePath));
            Assert.That(failure.Expanded, Is.GreaterThan(0));
            Assert.That(failure.Entity, Is.EqualTo(unit));
            Assert.That(failure.Unit, Is.EqualTo(1));
            Assert.That(failure.Request, Is.EqualTo(start.Request).And.EqualTo(state.Recovery.Request));
            Assert.That(failure.Command, Is.EqualTo(start.Command).And.EqualTo(state.Command));
            Assert.That(failure.Target, Is.EqualTo(start.Target).And.EqualTo(state.TargetVersion));
            Assert.That(failure.Grid, Is.EqualTo(start.Grid).And.EqualTo(state.Generation));
            TestContext.Out.WriteLine($"F2_FAILED outcome={failure.Outcome} expanded={failure.Expanded}");
        }

        [Test]
        public void ObservationBufferDropsWithoutOverwritingEarlierEvidence()
        {
            var buffer = new GameplayBenchmarkRunner.RecoveryEventBuffer(1);
            buffer.Add(new GameplayBenchmarkRunner.RecoverySample { Step = 12 });
            buffer.Add(new GameplayBenchmarkRunner.RecoverySample { Step = 13 });
            Assert.That(buffer.Count, Is.EqualTo(1));
            Assert.That(buffer.Dropped, Is.EqualTo(1));
            Assert.That(buffer.Samples[0].Step, Is.EqualTo(12));
            int stride = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<GameplayBenchmarkRunner.RecoverySample>();
            TestContext.Out.WriteLine($"F2_BUFFER eventBytes={stride} defaultPayloadBytes={4096 * stride}");
        }

        [Test]
        public void WorldDisposesWithSearchesOutstanding()
        {
            using var rig = new RecoveryRig(2);
            rig.Trigger();
            foreach (var unit in rig.Units)
                Assert.That(rig.State(unit).Recovery.Phase, Is.EqualTo(NavigationRecoveryPhase.Searching));
        }

        [Test]
        public void SearchWithFrontierRemainingReportsBudgetExceeded()
        {
            using var grid = new NavigationGrid(new int2(32, 32), float2.zero, 1);
            for (int z = 0; z < grid.Size.y; z++)
            for (int x = 0; x < grid.Size.x; x++)
            {
                var cell = new int2(x, z);
                grid.SetNode(cell, 0, 1, 3);
                for (int direction = 0; direction < 8; direction++)
                    if (grid.Contains(cell + NavigationGrid.Offset(direction)))
                        grid.ConnectDirected(cell, direction);
            }
            using var world = new World(nameof(SearchWithFrontierRemainingReportsBudgetExceeded));
            var spatial = world.GetOrCreateSystemManaged<UnitSpatialGridSystem>();
            using var workspace = new NavigationLocalDetourSearch.Workspace();
            var route = new FixedList128Bytes<int2>();
            route.Add(new int2(16, 16));
            route.Add(new int2(17, 16));
            route.Add(new int2(18, 16));
            // Require an impossible final ray while leaving an open search frontier.
            workspace.Schedule(grid, spatial.GetSnapshot(), Entity.Null, new float2(16.5f), .7f,
                route, new float2(30.5f), true);
            var result = workspace.Collect();
            Assert.That(result.Expanded, Is.EqualTo(256));
            Assert.That(result.Outcome, Is.EqualTo(LocalDetourOutcome.BudgetExceeded));
            Assert.That(result.Path.Length, Is.Zero);
        }

#if UNITY_EDITOR
        [TestCase(10)]
        [TestCase(16)]
        [TestCase(100)]
        public void SortedFormationRecordsCompletionAndBothSafetyStages(int count)
        {
            using var rig = new RecoveryRig(count, formation: true);
            var movement = rig.ObserveMovement();
            var actual = new float2[count];
            var previous = new float2[count];
            var anchors = new float2[count];
            var stall = new int[count];
            for (int index = 0; index < count; index++)
                actual[index] = anchors[index] = rig.Position(rig.Units[index]);

            const int frames = 1200;
            float minMovement = float.PositiveInfinity, minOverlap = float.PositiveInfinity;
            int longest = 0, illegal = 0, completed = 0, iterations = 0;
            long updateTicks = 0, updateBytes = 0;
            rig.Commands.IssueMove(new float2(26.5f, 7.5f));
            for (int frame = 0; frame < frames; frame++)
            {
                Array.Copy(actual, previous, count);
                rig.Step();
                updateTicks += rig.LastUpdateTicks;
                updateBytes += rig.LastUpdateBytes;
                iterations++;
                completed = 0;
                for (int index = 0; index < count; index++)
                {
                    Entity unit = rig.Units[index];
                    actual[index] = rig.Position(unit);
                    illegal += Allows(rig.Grid, previous[index], movement.Positions[index]) ? 0 : 1;
                    illegal += Allows(rig.Grid, movement.Positions[index], actual[index]) ? 0 : 1;
                    var state = rig.State(unit);
                    if (state.Status == NavigationMoveStatus.Arrived)
                    {
                        completed++;
                        Assert.That(actual[index],
                            Is.EqualTo(rig.Manager.GetComponentData<UnitMoveTarget>(unit).DestinationXZ));
                        continue;
                    }
                    if (math.distancesq(actual[index], anchors[index]) >= .0001f)
                    {
                        stall[index] = 0;
                        anchors[index] = actual[index];
                    }
                    else
                        longest = math.max(longest, ++stall[index]);
                }
                for (int left = 0; left < count; left++)
                for (int right = left + 1; right < count; right++)
                {
                    minMovement = math.min(minMovement, math.distance(movement.Positions[left], movement.Positions[right]));
                    minOverlap = math.min(minOverlap, math.distance(actual[left], actual[right]));
                }
                if (completed == count) break;
                if (rig.Navigation.PendingCount != 0) Thread.Sleep(1);
            }
            var recovery = rig.Recovery;
            TestContext.WriteLine(FormattableString.Invariant(
                $"F2_FORMATION,{count},{completed},{longest * .05:F2},{minMovement:F6},{minOverlap:F6},{illegal},{recovery.SearchesStarted},{recovery.SearchesFound},{recovery.NoReattachCount},{recovery.BudgetExceededCount},{recovery.CooldownCount},{recovery.RetryCount},{recovery.QueuePeak},{recovery.NativePayloadBytes},{iterations},{updateTicks * 1000d / Stopwatch.Frequency / iterations:F3},{updateBytes}"));
            Assert.That(minMovement, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(minOverlap, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(illegal, Is.Zero);
        }

        private static bool Allows(NavigationGrid grid, float2 from, float2 to)
        {
            return grid.TryWorldToCell(from, out var first) && grid.TryWorldToCell(to, out var last) &&
                NavigationMovementConstraint.Create(grid, first, last).Allows(from, to);
        }
#endif

        private sealed class RecoveryRig : IDisposable
        {
            private readonly World _world = new World(nameof(RecoveryRig));
            private readonly SimulationSystemGroup _group;
            private readonly UnitStuckDetectionSystem _detector;
            private readonly UnitSpawnSystem _spawn;
            private double _time;
            internal readonly UnitNavigationSystem Navigation;
            internal readonly UnitNavigationRecoverySystem Recovery;
            internal readonly UnitMoveCommandSystem Commands;
            internal readonly NavigationGrid Grid;
            internal readonly Entity[] Units;
            internal long LastUpdateTicks { get; private set; }
            internal long LastUpdateBytes { get; private set; }
            internal EntityManager Manager => _world.EntityManager;

            internal RecoveryRig(int count, bool formation = false)
            {
                Grid = new NavigationGrid(formation ? new int2(48, 36) : new int2(12, count * 2), float2.zero, 1);
                bool Walkable(int2 cell) => formation ? cell.y != 16 || cell.x < 16 || cell.x > 30 : (cell.y & 1) == 0;
                for (int z = 0; z < Grid.Size.y; z++)
                for (int x = 0; x < Grid.Size.x; x++)
                {
                    var cell = new int2(x, z);
                    bool walkable = Walkable(cell);
                    Grid.SetNode(cell, 0, 1, walkable ? (byte)3 : (byte)1);
                    if (!walkable) continue;
                    for (int direction = 0; direction < 4; direction++)
                    {
                        int2 next = cell + NavigationGrid.Offset(direction);
                        if (Grid.Contains(next) && Walkable(next)) Grid.ConnectDirected(cell, direction);
                    }
                }

                _group = _world.GetOrCreateSystemManaged<SimulationSystemGroup>();
                _spawn = AddSystem<UnitSpawnSystem>();
                Commands = AddSystem<UnitMoveCommandSystem>();
                AddSystem<UnitSpatialGridSystem>();
                Navigation = AddSystem<UnitNavigationSystem>();
                Recovery = AddSystem<UnitNavigationRecoverySystem>();
                AddSystem<UnitArrivalSystem>();
                AddSystem<UnitWaitingProbeSystem>();
                AddSystem<UnitMovementSystem>();
                AddSystem<UnitOverlapResolutionSystem>();
                _detector = AddSystem<UnitStuckDetectionSystem>();
                _group.SortSystems();
                Navigation.Configure(true, Grid);
                var settings = StuckDetectionSettings.Default;
                settings.EnableStuckDetection = true;
                _detector.Configure(settings);
                Step();
                Units = new Entity[count];
                for (int index = 0; index < count; index++)
                {
                    if (formation)
                    {
                        Entity actor = AddUnit(new float2(13.5f + index % 10 * 1.1f, 26.5f + index / 10 * .8f),
                            (ulong)(index + 1), null);
                        Manager.SetComponentEnabled<UnitSelected>(actor, true);
                        Manager.SetComponentData(actor, new UnitStats { MovementSpeed = 5 });
                        Units[index] = actor;
                        continue;
                    }
                    float z = index * 2 + .5f;
                    Units[index] = AddUnit(new float2(2.1f, z), (ulong)(index * 2 + 1), new float2(9.5f, z));
                    AddUnit(new float2(2.9f, z), (ulong)(index * 2 + 2), null);
                }
                if (!formation)
                    WaitUntil(() => Units.All(unit => State(unit).Status == NavigationMoveStatus.Following));
            }

#if UNITY_EDITOR
            internal PrototypeMovementObserver ObserveMovement()
            {
                var observer = AddSystem<PrototypeMovementObserver>();
                observer.Units = Units;
                observer.Positions = new float2[Units.Length];
                _group.SortSystems();
                return observer;
            }
#endif

            private T AddSystem<T>() where T : ComponentSystemBase, new()
            {
                var system = _world.GetOrCreateSystemManaged<T>();
                _group.AddSystemToUpdateList(system);
                return system;
            }

            private Entity AddUnit(float2 position, ulong id, float2? goal)
            {
                Entity unit = Manager.CreateEntity(typeof(UnitTag), typeof(UnitSelected), typeof(UnitId), typeof(UnitStats),
                    typeof(UnitMoveTarget), typeof(UnitNavigationState), typeof(UnitMovementProgress),
                    typeof(UnitArrivalState), typeof(UnitAvoidanceVelocity), typeof(LocalTransform),
                    typeof(UnitOverlapCorrection));
                Manager.SetComponentData(unit, new UnitId { Value = id });
                Manager.SetComponentData(unit, new UnitNavigationState { ModeVersion = Navigation.ModeVersion });
                Manager.SetComponentData(unit, LocalTransform.FromPosition(new float3(position.x, 0, position.y)));
                Manager.SetComponentEnabled<UnitSelected>(unit, false);
                if (goal.HasValue)
                    Manager.SetComponentData(unit, new UnitMoveTarget { DestinationXZ = goal.Value });
                Manager.SetComponentEnabled<UnitMoveTarget>(unit, goal.HasValue);
                return unit;
            }

            internal void Trigger()
            {
                foreach (Entity unit in Units)
                    Manager.SetComponentData(unit, new UnitMovementProgress
                    {
                        Epoch = _detector.Epoch, Initialized = true, State = UnitMovementState.Waiting,
                        FailedWindows = 2, ProbeCount = 2, NextProbe = double.PositiveInfinity
                    });
                Step();
            }

            internal UnitNavigationState State(Entity unit) => Manager.GetComponentData<UnitNavigationState>(unit);
            internal float2 Position(Entity unit) => Manager.GetComponentData<LocalTransform>(unit).Position.xz;

            internal void RequestReset(Entity unit)
            {
                Entity template = Manager.Instantiate(unit);
                Manager.AddComponent<Prefab>(template);
                Manager.SetComponentEnabled<UnitMoveTarget>(template, false);
                Manager.SetComponentData(template, default(UnitNavigationState));
                Manager.SetComponentData(template, default(UnitMovementProgress));
                Entity source = Manager.CreateEntity(typeof(PrototypeSpawnSource));
                Manager.SetComponentData(source, new PrototypeSpawnSource
                {
                    Request = new UnitSpawnRequest { Prefab = template, Spacing = .9f, Origin = new float3(30, 0, 30) }
                });
                Manager.AddComponent<PrototypeUnit>(unit);
                Assert.That(_spawn.RequestReset(100), Is.True);
            }

            internal void Step()
            {
                const float delta = .05f;
                int started = Recovery.SearchesStarted;
                _world.SetTime(new TimeData(_time += delta, delta));
                long timestamp = Stopwatch.GetTimestamp();
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                _group.Update();
                LastUpdateBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                LastUpdateTicks = Stopwatch.GetTimestamp() - timestamp;
                Assert.That(Recovery.SearchesStarted - started, Is.LessThanOrEqualTo(2));
            }

            internal void WaitUntil(Func<bool> condition)
            {
                for (int frame = 0; frame < 300 && !condition(); frame++)
                {
                    Step();
                    Thread.Sleep(1);
                }
                Assert.That(condition(), Is.True);
            }

            public void Dispose()
            {
                _world.Dispose();
                Grid.Dispose();
            }
        }
    }
}
