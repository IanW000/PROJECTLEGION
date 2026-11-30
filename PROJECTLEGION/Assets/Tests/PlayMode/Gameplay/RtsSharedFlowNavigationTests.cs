using System;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed class RtsSharedFlowNavigationTests
    {
        private static readonly ManualResetEventSlim ReaderRelease = new ManualResetEventSlim();

        [TestCase(false)]
        [TestCase(true)]
        public void DiagonalFollowingOrDisconnectedGoalPreservesActualPose(bool disconnected)
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(8, disconnected ? "split" : "open");
            using var rig = new FlowWorld(grid);
            var start = new float2(1.2f, 1.8f);
            var destination = new float2(6.7f, 6.25f);
            var unit = rig.Add(start);
            rig.Target(unit, destination);
            bool usedDiagonal = false;
            for (int step = 0; step < 400 && rig.Active(unit); step++)
            {
                float2 before = rig.Pose(unit);
                rig.Step();
                var nav = rig.State(unit);
                float2 after = rig.Pose(unit);
                if (!before.Equals(after))
                {
                    Assert.That(nav.Constraint.Allows(before, after), Is.True);
                    usedDiagonal |= nav.Flow.HasSegment && math.all(math.abs(nav.Flow.From - nav.Flow.To) == 1);
                }
                if (nav.Status == NavigationMoveStatus.Unreachable) break;
            }
            Assert.That(rig.Pose(unit), Is.EqualTo(disconnected ? start : destination));
            Assert.That(usedDiagonal, Is.EqualTo(!disconnected));
            if (disconnected) Assert.That(rig.State(unit).Status, Is.EqualTo(NavigationMoveStatus.Unreachable));
        }

        [Test]
        public void OutstandingReaderKeepsOldFieldChargedAcrossGridReplacement()
        {
            using var oldGrid = new NavigationGrid(new int2(512), float2.zero, 1);
            using var newGrid = new NavigationGrid(new int2(512), float2.zero, 1);
            oldGrid.SetNode(int2.zero, 0, 1, 3);
            newGrid.SetNode(int2.zero, 0, 1, 3);
            using var cache = new NavigationFlowFieldCache();
            cache.SetGrid(oldGrid);
            cache.Acquire(int2.zero, out var old);
            WaitFor(cache, old);
            Assert.That(cache.TryGetReady(old, out var view), Is.EqualTo(FlowFieldStatus.Ready));
            using var result = new NativeArray<int>(1, Allocator.Persistent);
            ReaderRelease.Reset();
            var reader = new DelayedRead { View = view, Result = result }.Schedule();
            try
            {
                Assert.That(cache.RegisterReader(old, reader), Is.True);
                JobHandle.ScheduleBatchedJobs();
                long bytesBefore = cache.PayloadBytes;
                cache.SetGrid(newGrid);
                cache.Tick();
                Assert.That(reader.IsCompleted, Is.False);
                Assert.That(cache.PayloadBytes, Is.EqualTo(bytesBefore));
                Assert.That(cache.TryGetReady(old, out _), Is.EqualTo(FlowFieldStatus.Invalidated));
                cache.Acquire(int2.zero, out var current);
                cache.Tick();
                Assert.That(cache.PayloadBytes, Is.EqualTo(bytesBefore + 9L * 512 * 512));
                Assert.That(cache.PeakPayloadBytes, Is.LessThanOrEqualTo(NavigationFlowFieldCache.Budget));
                TestContext.WriteLine($"M2_RETIRING oldFieldAndWorkspace={bytesBefore} overlappingPeak={cache.PeakPayloadBytes}");
                ReaderRelease.Set();
                WaitFor(cache, current);
            }
            finally
            {
                ReaderRelease.Set();
                reader.Complete();
            }
            Assert.That(result[0], Is.EqualTo((int)NavigationFlowState.Goal));
            cache.Dispose();
            Assert.That(cache.PayloadBytes, Is.Zero);
        }

        private struct DelayedRead : IJob
        {
            internal NavigationFlowView View;
            internal NativeArray<int> Result;
            public void Execute()
            {
                if (!ReaderRelease.Wait(TimeSpan.FromSeconds(10))) return;
                Result[0] = (int)View.Query(int2.zero, out _, out _);
            }
        }

        [Test]
        public void QueueIsBoundedAndReusesHandlesWithoutRevivingOldConsumers()
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(8, "open");
            using var cache = new NavigationFlowFieldCache();
            cache.SetGrid(grid);
            var handles = new FlowFieldHandle[32];
            for (int i = 0; i < handles.Length; i++)
                Assert.That(cache.Acquire(grid.AsReadOnly().Cell(i), out handles[i]), Is.EqualTo(FlowFieldStatus.Queued));
            Assert.That(cache.Acquire(new int2(7), out _), Is.EqualTo(FlowFieldStatus.Capacity));
            cache.Release(handles[0]);
            Assert.That(cache.Acquire(new int2(7), out var replacement), Is.EqualTo(FlowFieldStatus.Queued));
            Assert.That(replacement.Slot, Is.EqualTo(handles[0].Slot));
            Assert.That(replacement.Version, Is.Not.EqualTo(handles[0].Version));
            WaitFor(cache, handles[1]);
            Assert.That(cache.Builds, Is.LessThanOrEqualTo(2));
            Assert.That(cache.TryGetReady(replacement, out _), Is.EqualTo(FlowFieldStatus.Queued));
            Assert.That(cache.TryGetReady(handles[0], out _), Is.EqualTo(FlowFieldStatus.Invalidated));
            cache.Release(handles[0]);
            Assert.That(cache.References(replacement), Is.EqualTo(1));
        }

        [TestCase("backend")]
        [TestCase("navigation")]
        [TestCase("grid")]
        [TestCase("destroy")]
        [TestCase("reset")]
        public void InvalidatedConsumersCannotPublishOldSteering(string change)
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(16, "open");
            using var replacement = RtsNavigationFlowFieldTests.MakeGraph(16, "open");
            using var rig = new FlowWorld(grid);
            var unit = rig.Add(new float2(2.5f));
            rig.Command(new float2(14.5f));
            rig.Step();
            var cache = rig.Navigation.FlowCache;
            var old = rig.State(unit).Flow.Field;
            Assert.That(old.Version, Is.Not.Zero);
            var position = rig.Pose(unit);
            switch (change)
            {
                case "backend":
                    rig.Navigation.ConfigureFlowBackend(false);
                    break;
                case "navigation":
                    rig.Navigation.Configure(false, null);
                    break;
                case "grid":
                    grid.GateQueries();
                    rig.Navigation.Configure(true, replacement);
                    break;
                case "destroy":
                    rig.Manager.DestroyEntity(unit);
                    break;
                case "reset":
                    var prefab = rig.Add(new float2(1.5f));
                    rig.Manager.AddComponent<Prefab>(prefab);
                    rig.Manager.AddComponent<PrototypeUnit>(unit);
                    var source = rig.Manager.CreateEntity(typeof(PrototypeSpawnSource));
                    rig.Manager.SetComponentData(source, new PrototypeSpawnSource
                    {
                        Request = new UnitSpawnRequest { Prefab = prefab, Origin = new float3(2.5f, 0, 2.5f), Spacing = .9f }
                    });
                    Assert.That(rig.Spawn.RequestReset(100), Is.True);
                    break;
            }
            rig.Step();
            Assert.That(cache.References(old), Is.Zero);
            if (change is "destroy" or "reset")
                Assert.That(rig.Manager.Exists(unit), Is.False);
            else
            {
                Assert.That(rig.Pose(unit), Is.EqualTo(position));
                Assert.That(rig.State(unit).CanMove, Is.False);
                Assert.That(rig.State(unit).Flow.Field.Version, Is.Zero);
            }
            if (change != "destroy")
                Assert.That(cache.TryGetReady(old, out _), Is.EqualTo(FlowFieldStatus.Invalidated));
            if (change == "reset")
                Assert.That(rig.Spawn.Generation, Is.EqualTo(1u));
        }

        [Test]
        public void SteadyFollowingAllocatesNoManagedMemoryAndWorldReleasesNativePayload()
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(16, "open");
            NavigationFlowFieldCache cache;
            using (var rig = new FlowWorld(grid))
            {
                var unit = rig.Add(new float2(2.5f));
                rig.Manager.SetComponentData(unit, new UnitStats { MovementSpeed = 0 });
                rig.Target(unit, new float2(14.5f));
                for (int i = 0; i < 100 && !rig.State(unit).CanMove; i++) rig.Step();
                Assert.That(rig.State(unit).CanMove, Is.True);
                cache = rig.Navigation.FlowCache;
                for (int i = 0; i < 10; i++) rig.Step();
                long payload = cache.PayloadBytes;
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++) rig.Step();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                TestContext.WriteLine($"M2_STEADY steps=100 mainThreadGc={allocated} nativePayload={payload}");
                Assert.That(allocated, Is.Zero);
                Assert.That(cache.PayloadBytes, Is.EqualTo(payload));
                rig.Target(unit, new float2(13.5f, 12.5f));
                rig.Step();
                Assert.That(cache.Builds, Is.EqualTo(2));
            }
            Assert.That(cache.PayloadBytes, Is.Zero);
        }

        [TestCase(.8f, 1)]
        [TestCase(1.1f, 2)]
        public void CommandUnitsCompleteTheirPreciseOriginalSlots(float spacing, int fields)
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(8, "open");
            using var rig = new FlowWorld(grid);
            var first = rig.Add(new float2(1.5f, 3.1f));
            var second = rig.Add(new float2(3.5f, 3.9f));
            rig.Observer.First = first;
            rig.Observer.Second = second;
            rig.Command(new float2(6.5f, 3.5f), spacing);
            rig.Step();
            var firstSlot = rig.Manager.GetComponentData<UnitArrivalState>(first).OriginalSlot;
            var secondSlot = rig.Manager.GetComponentData<UnitArrivalState>(second).OriginalSlot;
            Assert.That(firstSlot, Is.Not.EqualTo(secondSlot));
            var firstField = rig.State(first).Flow.Field;
            var secondField = rig.State(second).Flow.Field;
            Assert.That(firstField.Equals(secondField), Is.EqualTo(fields == 1));
            Assert.That(rig.Navigation.FlowCache.References(firstField), Is.EqualTo(fields == 1 ? 2 : 1));
            float minimum = float.PositiveInfinity;
            for (int step = 0; step < 400 && (rig.Active(first) || rig.Active(second)); step++)
            {
                rig.Step();
                minimum = math.min(minimum, math.distance(rig.Pose(first), rig.Pose(second)));
            }
            Assert.That(rig.Pose(first), Is.EqualTo(firstSlot));
            Assert.That(rig.Pose(second), Is.EqualTo(secondSlot));
            Assert.That(rig.Manager.GetComponentData<UnitArrivalState>(first).Status, Is.EqualTo(ArrivalStatus.OriginalCompleted));
            Assert.That(rig.Manager.GetComponentData<UnitArrivalState>(second).Status, Is.EqualTo(ArrivalStatus.OriginalCompleted));
            Assert.That(minimum, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(rig.Observer.Minimum, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(rig.Navigation.FlowCache.Builds, Is.EqualTo(fields));
            Assert.That(rig.Navigation.Submitted, Is.Zero);
            TestContext.WriteLine($"M2_FORMATION fields={fields} minimumAfterMovement={rig.Observer.Minimum:R} minimumAfterOverlap={minimum:R}");
        }

        [Test]
        public void ReplacementCommandAndChangedTargetRebindTheOriginalConsumer()
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(8, "open", false);
            using var rig = new FlowWorld(grid);
            var unit = rig.Add(new float2(2.5f));
            rig.Command(new float2(6.5f, 2.5f));
            rig.Step();
            var original = rig.State(unit);
            Assert.That(original.Flow.Field.Version, Is.Not.Zero);

            var replacement = new float2(2.5f, 6.5f);
            rig.Command(replacement);
            rig.Step();
            var changed = rig.State(unit);
            Assert.That(changed.Command, Is.Not.EqualTo(original.Command));
            Assert.That(changed.Flow.Field, Is.Not.EqualTo(original.Flow.Field));
            Assert.That(changed.Destination, Is.EqualTo(replacement));

            var retarget = new float2(2.5f, 6.25f);
            rig.Target(unit, retarget);
            rig.Step();
            var rebound = rig.State(unit);
            Assert.That(rebound.TargetVersion, Is.GreaterThan(changed.TargetVersion));
            Assert.That(rebound.Destination, Is.EqualTo(retarget));
            for (int step = 0; step < 400 && rig.Active(unit); step++) rig.Step();
            Assert.That(rig.Pose(unit), Is.EqualTo(retarget));
            Assert.That(rig.Navigation.FlowCache.References(original.Flow.Field), Is.Zero);
        }

        [Test]
        public void OffCenterUnitFollowsWallOpeningThroughRealMovement()
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(8, "gate", false);
            using var rig = new FlowWorld(grid);
            var unit = rig.Add(new float2(1.3f, 5.8f));
            float2 destination = new float2(6.7f, 5.25f);
            rig.Target(unit, destination);
            bool usedGate = false;
            for (int step = 0; step < 400 && rig.Active(unit); step++)
            {
                float2 before = rig.Pose(unit);
                rig.Step();
                float2 after = rig.Pose(unit);
                var nav = rig.State(unit);
                Assert.That(nav.Count, Is.Zero);
                Assert.That(nav.RequestId, Is.Zero);
                if (before.Equals(after)) continue;
                Assert.That(nav.Constraint.Allows(before, after), Is.True);
                Assert.That(math.distance(before, after), Is.LessThanOrEqualTo(.251f));
                if (before.x < 4 && after.x >= 4)
                {
                    Assert.That(after.y, Is.InRange(2f, 3f));
                    usedGate = true;
                }
            }
            Assert.That(usedGate, Is.True);
            Assert.That(rig.Pose(unit), Is.EqualTo(destination));
            Assert.That(rig.Navigation.Submitted, Is.Zero);
            Assert.That(rig.Navigation.FlowCache.Builds, Is.EqualTo(1));
        }

        [Test]
        public void RequestsShareOneFieldAndReleaseTheirOwnReferences()
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(8, "open");
            using var cache = new NavigationFlowFieldCache();
            cache.SetGrid(grid);
            Assert.That(cache.Acquire(int2.zero, out var first), Is.EqualTo(FlowFieldStatus.Queued));
            Assert.That(cache.Acquire(int2.zero, out var second), Is.EqualTo(FlowFieldStatus.Queued));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(cache.References(first), Is.EqualTo(2));
            WaitFor(cache, first);
            Assert.That(cache.Builds, Is.EqualTo(1));
            cache.Release(first);
            cache.Release(second);
            Assert.That(cache.References(first), Is.Zero);
            Assert.That(cache.Acquire(int2.zero, out var reused), Is.EqualTo(FlowFieldStatus.Ready));
            Assert.That(reused, Is.EqualTo(first));
            cache.SetGrid(null);
            Assert.That(cache.TryGetReady(first, out _), Is.EqualTo(FlowFieldStatus.Invalidated));
            cache.SetGrid(grid);
            Assert.That(cache.Acquire(int2.zero, out var replacement), Is.EqualTo(FlowFieldStatus.Queued));
            WaitFor(cache, replacement);
            Assert.That(cache.Builds, Is.EqualTo(2));
        }

        [Test]
        public void BudgetDefersAdditionalFieldsUntilAReferenceIsReleased()
        {
            using var grid = new NavigationGrid(new int2(512), float2.zero, 1);
            for (int i = 0; i < 4; i++) grid.SetNode(new int2(i, 0), 0, 1, 3);
            using var cache = new NavigationFlowFieldCache();
            cache.SetGrid(grid);
            var handles = new FlowFieldHandle[4];
            for (int i = 0; i < handles.Length; i++)
            {
                Assert.That(cache.Acquire(new int2(i, 0), out handles[i]), Is.EqualTo(FlowFieldStatus.Queued));
                if (i < 3) WaitFor(cache, handles[i]);
            }
            cache.Tick();
            Assert.That(cache.TryGetReady(handles[3], out _), Is.EqualTo(FlowFieldStatus.Queued));
            cache.Release(handles[0]);
            WaitFor(cache, handles[3]);
            Assert.That(cache.TryGetReady(handles[0], out _), Is.EqualTo(FlowFieldStatus.Invalidated));
            Assert.That(cache.PeakPayloadBytes, Is.LessThanOrEqualTo(NavigationFlowFieldCache.Budget));
            TestContext.WriteLine($"M2_BUDGET peak={cache.PeakPayloadBytes} limit={NavigationFlowFieldCache.Budget}");
        }

        private static void WaitFor(NavigationFlowFieldCache cache, FlowFieldHandle handle)
        {
            long deadline = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                cache.Tick();
                if (cache.TryGetReady(handle, out _) == FlowFieldStatus.Ready) return;
                Thread.Yield();
            }
            Assert.Fail("Shared field did not publish.");
        }

        private sealed class FlowWorld : IDisposable
        {
            private readonly World _world = new World("Shared Flow PlayMode");
            private readonly SimulationSystemGroup _group;
            private readonly UnitMoveCommandSystem _commands;
            internal readonly UnitNavigationSystem Navigation;
            internal readonly UnitSpawnSystem Spawn;
            internal readonly FlowApplyObserver Observer;
            private int _step, _units;
            internal EntityManager Manager => _world.EntityManager;

            internal FlowWorld(NavigationGrid grid)
            {
                _group = _world.GetOrCreateSystemManaged<SimulationSystemGroup>();
                Spawn = AddSystem<UnitSpawnSystem>();
                _commands = AddSystem<UnitMoveCommandSystem>();
                Navigation = AddSystem<UnitNavigationSystem>();
                AddSystem<UnitSpatialGridSystem>();
                AddSystem<UnitNavigationRecoverySystem>();
                AddSystem<UnitArrivalSystem>();
                AddSystem<UnitWaitingProbeSystem>();
                AddSystem<UnitMovementSystem>();
                Observer = AddSystem<FlowApplyObserver>();
                AddSystem<UnitOverlapResolutionSystem>();
                AddSystem<UnitStuckDetectionSystem>();
                AddSystem<TransformSystemGroup>();
                _group.SortSystems();
                Assert.That(Navigation.FlowEnabled, Is.False);
                Navigation.ConfigureFlowBackend(true);
                Navigation.Configure(true, grid);
                Step();
            }

            private T AddSystem<T>() where T : ComponentSystemBase
            {
                var system = _world.GetOrCreateSystemManaged<T>();
                _group.AddSystemToUpdateList(system);
                return system;
            }

            internal Entity Add(float2 position)
            {
                var entity = Manager.CreateEntity(typeof(UnitTag), typeof(UnitSelected), typeof(UnitId),
                    typeof(UnitStats), typeof(UnitMoveTarget), typeof(UnitNavigationState), typeof(UnitMovementProgress),
                    typeof(UnitArrivalState), typeof(UnitAvoidanceVelocity), typeof(LocalTransform), typeof(UnitOverlapCorrection));
                Manager.SetComponentData(entity, new UnitId { Value = (ulong)++_units });
                Manager.SetComponentData(entity, new UnitStats { MovementSpeed = 5 });
                Manager.SetComponentData(entity, LocalTransform.FromPosition(new float3(position.x, 0, position.y)));
                Manager.SetComponentEnabled<UnitMoveTarget>(entity, false);
                return entity;
            }

            internal void Target(Entity entity, float2 destination)
            {
                Manager.SetComponentData(entity, new UnitMoveTarget { DestinationXZ = destination });
                Manager.SetComponentEnabled<UnitMoveTarget>(entity, true);
            }

            internal void Command(float2 destination, float spacing = RectangularFormation.DefaultSpacing) =>
                _commands.IssueMove(new float3(destination.x, 0, destination.y), spacing);
            internal bool Active(Entity entity) => Manager.IsComponentEnabled<UnitMoveTarget>(entity);
            internal float2 Pose(Entity entity) => Manager.GetComponentData<LocalTransform>(entity).Position.xz;
            internal UnitNavigationState State(Entity entity) => Manager.GetComponentData<UnitNavigationState>(entity);

            internal void Step()
            {
                _world.SetTime(new TimeData(++_step * .05, .05f));
                _group.Update();
                Manager.CompleteAllTrackedJobs();
                Thread.Yield();
            }

            public void Dispose() => _world.Dispose();
        }
    }

    [DisableAutoCreation]
    [UpdateAfter(typeof(UnitMovementSystem))]
    [UpdateBefore(typeof(UnitOverlapResolutionSystem))]
    internal partial class FlowApplyObserver : SystemBase
    {
        internal Entity First, Second;
        internal float Minimum = float.PositiveInfinity;

        protected override void OnUpdate()
        {
            if (First == Entity.Null || Second == Entity.Null) return;
            var first = EntityManager.GetComponentData<LocalTransform>(First).Position.xz;
            var second = EntityManager.GetComponentData<LocalTransform>(Second).Position.xz;
            Minimum = math.min(Minimum, math.distance(first, second));
        }
    }
}
