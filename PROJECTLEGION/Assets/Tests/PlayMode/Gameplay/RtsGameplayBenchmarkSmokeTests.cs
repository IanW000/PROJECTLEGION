using NUnit.Framework;
using Unity.Mathematics;
using Unity.Entities;
using System.Reflection;
using System.Threading;

namespace ProjectLegion.Gameplay.Tests
{
#if UNITY_EDITOR
    public sealed partial class RtsUnitNavigationTests
    {
        [TestCase("R1", false, 65, 0, false)]
        [TestCase("R2", true, 65, 1, true)]
        [TestCase("R3", true, 65, 1, false)]
        [TestCase("R4OFF", false, 64, 0, true)]
        [TestCase("R4ON", true, 64, 0, true)]
        public void BenchmarkRecaptureProfilesDispatchThroughLiveSystems(string scenario, bool enabled,
            int neighbors, int recaptures, bool found)
        {
            var positions = GameplayBenchmarkInput.RecaptureSpawns(GameplayBenchmarkInput.RecaptureProfile(scenario));
            using var rig = new Simulation(GameplayBenchmarkInput.CreateRecaptureGrid(), true, local: true, sortSystems: true);
            var units = new Entity[positions.Length];
            var recovery = ConfigureFullRoutePipeline(rig, units);
            Assert.That(recovery.ConservativeSnapshotRecaptureEnabled, Is.False);
            recovery.ConservativeSnapshotRecaptureEnabled = enabled;
            recovery.ObserveRecovery = true;
            var events = new System.Collections.Generic.List<UnitNavigationRecoverySystem.RecoveryEvent>();
            recovery.RecoveryObserved = events.Add;
            for (int i = 0; i < units.Length; i++)
            {
                units[i] = rig.Add(((float3)positions[i]).xz);
                rig.Manager.SetComponentEnabled<UnitSelected>(units[i], i == 0);
            }
            var actor = units[0];
            rig.Manager.SetComponentData(actor, new UnitStats());
            rig.Command(GameplayBenchmarkInput.RecaptureClick);
            for (int i = 0; i < 120 && rig.State(actor).Status != NavigationMoveStatus.Following; i++)
            {
                rig.Step(units);
                Thread.Sleep(1);
            }
            var nav = rig.State(actor);
            Assert.That(nav.Status, Is.EqualTo(NavigationMoveStatus.Following));
            Assert.That(rig.Position(actor), Is.EqualTo(GameplayBenchmarkInput.RecaptureOrigin));
            var enqueue = typeof(UnitNavigationRecoverySystem).GetMethod("Enqueue", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(enqueue, Is.Not.Null);
            object[] args = { nav, actor, 0ul, rig.TestWorld.Time.ElapsedTime };
            enqueue.Invoke(recovery, args);
            rig.Manager.SetComponentData(actor, (UnitNavigationState)args[0]);
            rig.Manager.SetComponentData(actor, new UnitStats { MovementSpeed = 5 });
            float traveled = 0;
            for (int i = 0; i < 180; i++)
            {
                float2 previous = rig.Position(actor);
                rig.Step(units);
                traveled += math.distance(previous, rig.Position(actor));
                if (recovery.ObservedReattachments > 0 || recovery.ObservedFailures > 0) break;
                Thread.Sleep(1);
            }
            var workspaces = (NavigationLocalDetourSearch.Workspace[])typeof(UnitNavigationRecoverySystem)
                .GetField("_workspaces", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(recovery);
            Assert.That(events.Count, Is.GreaterThanOrEqualTo(2));
            var capture = workspaces[0].LastCapture;
            TestContext.Out.WriteLine($"{scenario}: {capture.FirstEnumerated}/{capture.SecondEnumerated}, retained={capture.Retained}, " +
                $"excluded={capture.Excluded}, phase={events[events.Count - 1].Phase}, travel={traveled}");
            Assert.That(capture.FirstEnumerated, Is.EqualTo(neighbors));
            Assert.That(capture.Recaptures, Is.EqualTo(recaptures));
            Assert.That(recovery.SearchesFound, Is.EqualTo(found ? 1 : 0));
            Assert.That(recovery.ObservedAcceptances, Is.EqualTo(found ? 1 : 0));
            Assert.That(recovery.ObservedReattachments, Is.EqualTo(found ? 1 : 0));
            if (found) Assert.That(traveled, Is.GreaterThan(0));
            else Assert.That(events[events.Count - 1].Outcome, Is.EqualTo(LocalDetourOutcome.SnapshotUnavailable));
            foreach (var entry in events)
            {
                Assert.That(entry.Request, Is.EqualTo(events[0].Request));
                Assert.That(entry.Entity, Is.EqualTo(actor));
                Assert.That(entry.Command, Is.EqualTo(nav.Command));
                Assert.That(entry.Target, Is.EqualTo(nav.TargetVersion));
                Assert.That(entry.Grid, Is.EqualTo(nav.Generation));
            }
        }
    }
#endif
    public sealed class RtsGameplayBenchmarkSmokeTests
    {
        [TestCase("R1", 65, 12)]
        [TestCase("R2", 65, 12)]
        [TestCase("R3", 65, 0)]
        [TestCase("R4OFF", 64, 12)]
        [TestCase("R4ON", 64, 12)]
        public void RecaptureBakeInputsHaveTheExpectedCaptureDomain(string scenario, int neighbors, int excluded)
        {
            string profile = GameplayBenchmarkInput.RecaptureProfile(scenario);
            var positions = GameplayBenchmarkInput.RecaptureSpawns(profile);
            Assert.That(positions.Length, Is.EqualTo(neighbors + 1));
            using var grid = GameplayBenchmarkInput.CreateRecaptureGrid();
            var origin = ((float3)positions[0]).xz;
            Assert.That(origin, Is.EqualTo(GameplayBenchmarkInput.RecaptureOrigin));
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, .7f, out var region), Is.True);
            int outside = 0;
            for (int i = 0; i < positions.Length; i++)
            {
                float2 position = ((float3)positions[i]).xz;
                Assert.That(grid.TryWorldToCell(position, out var cell) && grid.AsReadOnly().IsWalkable(cell), Is.True);
                Assert.That(math.distance(origin, position), Is.LessThan(NavigationLocalDetourSearch.OccupancyRadius + .7f));
                if (i > 0 && region.CanExclude(position)) outside++;
                for (int j = 0; j < i; j++)
                    Assert.That(math.distance(position, ((float3)positions[j]).xz), Is.GreaterThanOrEqualTo(.7f));
            }
            Assert.That(outside, Is.EqualTo(excluded));
            Assert.That(GameplayBenchmarkInput.RecaptureProfile("K1"), Is.Null);
        }

        [Test]
        public void FixedBenchmarkInputsHaveSafeSpawnsAndConnectedFormationGoals()
        {
            using var flat = GameplayBenchmarkInput.CreateGrid(false);
            using var wall = GameplayBenchmarkInput.CreateGrid(true);
            GameplayBenchmarkInput.Validate(flat);
            GameplayBenchmarkInput.Validate(wall);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(12, 23)), Is.False);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(29, 23)), Is.False);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(11, 23)), Is.True);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(30, 23)), Is.True);
        }
    }
}
