#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed partial class RtsUnitNavigationTests
    {
        [Test]
        public void K1AdmissionRequiresEveryStageBeforeDispatch()
        {
            var gate = new GameplayBenchmarkRunner.AdmissionGate();
            var phases = (GameplayBenchmarkRunner.AdmissionPhase[])Enum.GetValues(typeof(GameplayBenchmarkRunner.AdmissionPhase));
            for (int i = 1; i < phases.Length; i++)
            {
                Assert.Throws<InvalidOperationException>(() => gate.Advance(phases[i], false, "fixture rejection"));
                Assert.That(gate.Phase, Is.EqualTo(phases[i - 1]));
                if (i < phases.Length - 1)
                    Assert.Throws<InvalidOperationException>(() =>
                        gate.Advance(GameplayBenchmarkRunner.AdmissionPhase.Dispatched, true, "out of order"));
                gate.Advance(phases[i], true, "valid fixture");
            }
            Assert.That(gate.Phase, Is.EqualTo(GameplayBenchmarkRunner.AdmissionPhase.Dispatched));
            Assert.Throws<InvalidOperationException>(() => gate.Advance(gate.Phase, true, "second dispatch"));
        }

        [Test]
        public void K1AdmissionRejectsStalePoolAndNonUnitPixels()
        {
            var snapshot = new UnitNavigationSystem.CapacitySnapshot { FreeSlots = 128 };
            Assert.That(GameplayBenchmarkRunner.AdmissionGate.IdlePool(snapshot), Is.False);
            snapshot.Step = 3;
            Assert.That(GameplayBenchmarkRunner.AdmissionGate.IdlePool(snapshot), Is.True);
            snapshot.Reservations = 1;
            Assert.That(GameplayBenchmarkRunner.AdmissionGate.IdlePool(snapshot), Is.False);
            snapshot.Reservations = 0;
            snapshot.FreeSlots--;
            Assert.That(GameplayBenchmarkRunner.AdmissionGate.IdlePool(snapshot), Is.False);
            var pixels = new[] { new UnityEngine.Color32(0, 0, 0, 255), new UnityEngine.Color32(60, 100, 60, 255) };
            Assert.That(GameplayBenchmarkRunner.AdmissionGate.UnitPixels(pixels), Is.Zero);
            pixels[1] = new UnityEngine.Color32(80, 200, 150, 255);
            Assert.That(GameplayBenchmarkRunner.AdmissionGate.UnitPixels(pixels), Is.EqualTo(1));
        }

        [Test]
        public void K1AdmissionProbeCannotReplaceExistingEvidence()
        {
            string path = System.IO.Path.Combine(UnityEngine.Application.temporaryCachePath, Guid.NewGuid().ToString("N"));
            try
            {
                GameplayBenchmarkRunner.AdmissionGate.ProbeOutput(path);
                Assert.Throws<System.IO.IOException>(() => GameplayBenchmarkRunner.AdmissionGate.ProbeOutput(path));
                string evidence = System.IO.Path.Combine(path, "admission-probe.txt");
                Assert.That(System.IO.File.ReadAllBytes(evidence), Is.EqualTo(new byte[] { 1 }));
                System.IO.File.Delete(evidence);
            }
            finally
            {
                if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path);
            }
        }

        [Test]
        public void K1SafetyPreservesFirstViolationAndCountsPairsOnce()
        {
            var positions = new[] { new float2(1.3f), new float2(1.5f, 1.3f), new float2(1.6f, 1.3f) };
            var checker = new BenchmarkSeparation(new int2(4), positions.Length);
            var evidence = checker.Collect(positions);
            Assert.That(evidence.Candidates, Is.EqualTo(3));
            Assert.That(evidence.Violations, Is.EqualTo(3));
            Assert.That(evidence.First, Is.EqualTo(0));
            Assert.That(evidence.Second, Is.EqualTo(1));
            Assert.That(evidence.ViolationDistance, Is.EqualTo(.2f).Within(.000001f));
            Assert.That(evidence.MinimumDistance, Is.EqualTo(.1f).Within(.000001f));
        }

        [Test]
        public void CapacityProfilesMatchBakedSpawnIndices()
        {
            Assert.That(GameplayBenchmarkInput.TryScenario("Legacy", "C", out int legacy), Is.True);
            Assert.That(legacy, Is.EqualTo(100));
            Assert.That(GameplayBenchmarkInput.TryScenario("Capacity", "K1", out int simultaneous), Is.True);
            Assert.That(GameplayBenchmarkInput.TryScenario("Capacity", "K2", out int batched), Is.True);
            Assert.That(simultaneous, Is.EqualTo(1000));
            Assert.That(batched, Is.EqualTo(simultaneous));
            Assert.That(GameplayBenchmarkInput.TryScenario("Small", "Small", out int smoke), Is.True);
            Assert.That(smoke, Is.EqualTo(27));
            Assert.That(GameplayBenchmarkInput.TryScenario("Small", "K1", out _), Is.False);
            Assert.That(GameplayBenchmarkInput.TryScenario("Capacity", "A", out _), Is.False);
            for (int i = 0; i < simultaneous; i++)
                Assert.That(GameplayBenchmarkInput.CapacitySpawnIndex(GameplayBenchmarkInput.CapacitySpawnPosition(false, i), false), Is.EqualTo(i));
            for (int i = 0; i < smoke; i++)
                Assert.That(GameplayBenchmarkInput.CapacitySpawnIndex(GameplayBenchmarkInput.CapacitySpawnPosition(true, i), true), Is.EqualTo(i));
        }

        [Test]
        public void CapacitySeparationMatchesBruteForceAcrossBuckets()
        {
            var samples = new[]
            {
                new[] { new float2(1.39f, 1.39f), new float2(1.41f, 1.41f), new float2(6, 6) },
                new[] { new float2(0, 0), new float2(1.4f, 0), new float2(8, 8) },
                new[] { new float2(0, 0), new float2(3, 3), new float2(8, 8) },
                new[] { new float2(159.99f, 127.99f), new float2(159.98f, 127.97f), new float2(0, 0) }
            };
            foreach (var positions in samples)
                VerifyBuckets(positions);
            var random = new Unity.Mathematics.Random(810);
            var cloud = new float2[128];
            for (int trial = 0; trial < 16; trial++)
            {
                for (int index = 0; index < cloud.Length; index++)
                    cloud[index] = random.NextFloat2(new float2(0), new float2(160, 128));
                VerifyBuckets(cloud);
            }

            static void VerifyBuckets(float2[] positions)
            {
                var buckets = new BenchmarkSeparation(new int2(160, 128), positions.Length);
                float best = float.PositiveInfinity;
                for (int i = 0; i < positions.Length; i++)
                for (int j = 0; j < i; j++)
                    best = math.min(best, math.distance(positions[i], positions[j]));
                float actual = buckets.Measure(positions);
                if (best > BenchmarkSeparation.Radius) Assert.That(float.IsPositiveInfinity(actual), Is.True);
                else Assert.That(actual, Is.EqualTo(best).Within(.000001f));
                Assert.That(buckets.Measure(positions), Is.EqualTo(actual));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CapacityPreflightGeometryWithoutSimulatedUnits(bool batched)
        {
            using var grid = GameplayBenchmarkInput.CreateCapacityGrid();
            int groupSize = GameplayBenchmarkInput.CapacityGroupSize;
            int count = groupSize * GameplayBenchmarkInput.CapacityGroupCount;
            using var storage = new NativeArray<FormationSlotAssignment.Unit>(count, Allocator.Temp);
            var starts = new float2[count];
            var slots = new float2[count];
            var sourceCells = new HashSet<int2>();
            var goalCells = new HashSet<int2>();
            var graph = grid.AsReadOnly();
            for (int i = 0; i < count; i++)
            {
                starts[i] = GameplayBenchmarkInput.CapacityStart(i / groupSize, i % groupSize);
                var unit = new FormationSlotAssignment.Unit { Id = (ulong)(i + 1), Position = starts[i] };
                var units = storage;
                units[i] = unit;
                Assert.That(grid.TryWorldToCell(starts[i], out var cell) && graph.IsWalkable(cell), Is.True);
                Assert.That(sourceCells.Add(cell), Is.True);
            }

            int block = batched ? groupSize : count;
            float minDistance = float.PositiveInfinity, maxDistance = 0;
            double distanceSum = 0;
            for (int offset = 0; offset < count; offset += block)
            {
                var recipients = storage.GetSubArray(offset, block);
                float2 click = batched ? GameplayBenchmarkInput.CapacityGroupDestination(offset / groupSize)
                    : GameplayBenchmarkInput.CapacityCommonDestination;
                var formation = FormationSlotAssignment.Sort(recipients, click, GameplayBenchmarkInput.CapacitySpacing);
                Assert.That(formation.Columns, Is.EqualTo(batched ? 10 : 32));
                for (int j = 0; j < block; j++)
                {
                    int index = (int)recipients[j].Id - 1;
                    float2 target = slots[index] = formation.GetSlot(j);
                    Assert.That(grid.TryWorldToCell(target, out var goal) && graph.IsWalkable(goal), Is.True);
                    Assert.That(goalCells.Add(goal), Is.True);
                    Assert.That(target.y, Is.GreaterThan(starts[index].y + 1f));
                    float distance = math.distance(starts[index], target);
                    minDistance = math.min(minDistance, distance);
                    maxDistance = math.max(maxDistance, distance);
                    distanceSum += distance;
                }
            }
            float startGap = float.PositiveInfinity, slotGap = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            for (int j = 0; j < i; j++)
            {
                startGap = math.min(startGap, math.distance(starts[i], starts[j]));
                slotGap = math.min(slotGap, math.distance(slots[i], slots[j]));
            }
            Assert.That(startGap, Is.GreaterThanOrEqualTo(1.0999f));
            Assert.That(slotGap, Is.GreaterThanOrEqualTo(1.0999f));
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"CAPACITY_GEOMETRY batched={batched} count={count} sourceCells={sourceCells.Count} goalCells={goalCells.Count} startGap={startGap:F6} slotGap={slotGap:F6} distanceMin={minDistance:F3} distanceMean={distanceSum / count:F3} distanceMax={maxDistance:F3}"));
        }

        [TestCase("Off")]
        [TestCase("Performance")]
        [TestCase("Diagnostic")]
        public void CapacityPreflightGroupCommandsRetainOwnership(string observation)
        {
            const int groupCount = 3, groupSize = 6, count = groupCount * groupSize;
            using var rig = new Simulation(GameplayBenchmarkInput.CreateCapacityGrid(), true, local: true, sortSystems: true);
            var units = new Entity[count];
            var recovery = ConfigureFullRoutePipeline(rig, units);
            rig.Commands.ConfigureFormation(default);
            rig.Navigation.ObserveCapacity = recovery.ObserveRecovery = observation != "Off";
            var events = observation == "Diagnostic" ? new GameplayBenchmarkRunner.RecoveryEventBuffer(4096) : null;
            if (events != null)
                recovery.RecoveryObserved = entry => events.Add(new GameplayBenchmarkRunner.RecoverySample { Event = entry });
            Assert.That(rig.Navigation.FlowEnabled, Is.False);
            Assert.That(recovery.FinalApproachEnabled, Is.False);
            var original = new float2[count];
            var versions = new uint[count];
            var goals = new HashSet<int2>();
            for (int i = 0; i < count; i++)
            {
                int group = GameplayBenchmarkInput.CapacityGroupAtBatch(i / groupSize);
                float2 center = GameplayBenchmarkInput.CapacityGroupCenter(group);
                int index = i % groupSize;
                units[i] = rig.Add(center + new float2(index % 3 - 1, index / 3 - .5f) * GameplayBenchmarkInput.CapacitySpacing);
                rig.Manager.SetComponentEnabled<UnitSelected>(units[i], false);
            }
            for (int step = 0; step < 600; step++)
            {
                int batch = step / GameplayBenchmarkInput.CapacityCommandInterval;
                bool issued = batch < groupCount && step % GameplayBenchmarkInput.CapacityCommandInterval == 0;
                if (issued)
                {
                    for (int i = 0; i < count; i++)
                        rig.Manager.SetComponentEnabled<UnitSelected>(units[i], i / groupSize == batch);
                    float2 click = GameplayBenchmarkInput.CapacityGroupDestination(GameplayBenchmarkInput.CapacityGroupAtBatch(batch));
                    rig.Command(new float3(click.x, 0, click.y), GameplayBenchmarkInput.CapacitySpacing);
                }
                rig.Step(units);
                for (int i = 0; i < count; i++)
                {
                    int group = i / groupSize;
                    var state = rig.Manager.GetComponentData<UnitArrivalState>(units[i]);
                    if (issued && group == batch)
                    {
                        Assert.That(state.CommandVersion, Is.Not.Zero);
                        versions[i] = state.CommandVersion;
                        original[i] = state.OriginalSlot;
                        Assert.That(rig.Grid.TryWorldToCell(original[i], out var cell) &&
                            rig.Grid.AsReadOnly().IsWalkable(cell), Is.True);
                        Assert.That(goals.Add(cell), Is.True);
                        Assert.That(rig.State(units[i]).Command, Is.EqualTo((ulong)batch + 1));
                    }
                    else if (group > batch)
                    {
                        Assert.That(state.CommandVersion, Is.Zero);
                        Assert.That(rig.Manager.IsComponentEnabled<UnitMoveTarget>(units[i]), Is.False);
                    }
                    else if (versions[i] != 0)
                    {
                        Assert.That(state.CommandVersion, Is.EqualTo(versions[i]));
                        Assert.That(state.OriginalSlot, Is.EqualTo(original[i]));
                        if (state.Status != ArrivalStatus.OriginalCompleted)
                            Assert.That(rig.State(units[i]).Command, Is.EqualTo((ulong)group + 1));
                        if (issued && group == batch - 1)
                            Assert.That(state.Status, Is.Not.EqualTo(ArrivalStatus.OriginalCompleted));
                    }
                }
                if (observation != "Off")
                {
                    var capacity = rig.Navigation.Capacity;
                    Assert.That(capacity.Owners + capacity.FreeSlots, Is.EqualTo(128));
                    Assert.That(capacity.Allocated - capacity.Released, Is.EqualTo(capacity.Owners));
                    Assert.That(capacity.Timeouts, Is.Zero);
                }
                if (rig.Navigation.PendingCount != 0) System.Threading.Thread.Sleep(1);
            }
            foreach (Entity unit in units)
            {
                var state = rig.Manager.GetComponentData<UnitArrivalState>(unit);
                Assert.That(state.Status, Is.EqualTo(ArrivalStatus.OriginalCompleted));
                Assert.That(rig.Position(unit), Is.EqualTo(state.OriginalSlot));
            }
            Assert.That(rig.Navigation.CapacityFailures, Is.Zero);
            Assert.That(recovery.SearchesStarted, Is.Zero);
            if (events != null) Assert.That(events.Dropped, Is.Zero);
            if (observation != "Off") Assert.That(rig.Navigation.Capacity.Owners, Is.Zero);
            TestContext.Out.WriteLine($"CAPACITY_GROUPS mode={observation} groups={groupCount} count={count} steps=600 owners={rig.Navigation.Capacity.Owners} f2={recovery.SearchesStarted}");
        }
    }
}
#endif
