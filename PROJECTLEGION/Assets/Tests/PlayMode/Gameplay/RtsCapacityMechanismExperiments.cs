#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed partial class RtsUnitNavigationTests
    {
        private const int BlockingActorCount = 4;
        private const int BlockingUnitCount = 12;
        private const int BlockingWindow = 360;
        private static readonly float2 BlockingClick = new float2(6, 15);

        [Test]
        public void CapacityMechanismPairedBlocking()
        {
            using var blocked = new Simulation(OpenGrid(12, 20, (_, _) => true), true, local: true, sortSystems: true);
            using var cleared = new Simulation(OpenGrid(12, 20, (_, _) => true), true, local: true, sortSystems: true);
            var blockedUnits = PrepareBlockingWorld(blocked, true, out var blockedRecovery);
            var clearedUnits = PrepareBlockingWorld(cleared, false, out var clearedRecovery);

            Assert.That(blocked.Grid.Size, Is.EqualTo(cleared.Grid.Size));
            Assert.That(blocked.Grid.CellSize, Is.EqualTo(cleared.Grid.CellSize));
            Assert.That(blocked.Grid.Origin, Is.EqualTo(cleared.Grid.Origin));
            for (int z = 0; z < blocked.Grid.Size.y; z++)
            for (int x = 0; x < blocked.Grid.Size.x; x++)
            {
                var cell = new int2(x, z);
                Assert.That(blocked.Grid.AsReadOnly().IsWalkable(cell), Is.EqualTo(cleared.Grid.AsReadOnly().IsWalkable(cell)));
                for (int direction = 0; direction < 4; direction++)
                    Assert.That(blocked.Grid.IsConnected(cell, direction), Is.EqualTo(cleared.Grid.IsConnected(cell, direction)));
            }
            var initial = new float2[BlockingActorCount];
            for (int i = 0; i < blockedUnits.Length; i++)
            {
                Assert.That(blocked.Manager.GetComponentData<UnitId>(blockedUnits[i]).Value,
                    Is.EqualTo(cleared.Manager.GetComponentData<UnitId>(clearedUnits[i]).Value));
                Assert.That(i < BlockingActorCount, Is.EqualTo(blocked.Manager.IsComponentEnabled<UnitSelected>(blockedUnits[i])));
                Assert.That(i < BlockingActorCount, Is.EqualTo(cleared.Manager.IsComponentEnabled<UnitSelected>(clearedUnits[i])));
                Assert.That(blocked.Manager.GetComponentData<UnitStats>(blockedUnits[i]),
                    Is.EqualTo(cleared.Manager.GetComponentData<UnitStats>(clearedUnits[i])));
                if (i >= BlockingActorCount) continue;
                initial[i] = blocked.Position(blockedUnits[i]);
                Assert.That(initial[i], Is.EqualTo(cleared.Position(clearedUnits[i])));
            }
            Assert.That(blocked.TestWorld.GetExistingSystemManaged<UnitMovementSystem>().CollisionRadius,
                Is.EqualTo(cleared.TestWorld.GetExistingSystemManaged<UnitMovementSystem>().CollisionRadius));
            Assert.That(UnitNavigationSystem.RouteSlots, Is.EqualTo(128));
            Assert.That(blocked.Navigation.Capacity.FreeSlots, Is.EqualTo(128));
            Assert.That(cleared.Navigation.Capacity.FreeSlots, Is.EqualTo(128));

            foreach (Simulation rig in new[] { blocked, cleared })
                rig.Command(new float3(BlockingClick.x, 0, BlockingClick.y), RectangularFormation.DefaultSpacing);
            blocked.Step(blockedUnits);
            cleared.Step(clearedUnits);
            var goals = new float2[BlockingActorCount];
            for (int i = 0; i < blockedUnits.Length; i++)
            {
                var a = blocked.Manager.GetComponentData<UnitArrivalState>(blockedUnits[i]);
                var b = cleared.Manager.GetComponentData<UnitArrivalState>(clearedUnits[i]);
                Assert.That(a.HasCommand, Is.EqualTo(i < BlockingActorCount));
                Assert.That(b.HasCommand, Is.EqualTo(a.HasCommand));
                if (!a.HasCommand) continue;
                goals[i] = a.OriginalSlot;
                Assert.That(b.OriginalSlot, Is.EqualTo(goals[i]));
                Assert.That(blocked.State(blockedUnits[i]).Command, Is.EqualTo(1));
                Assert.That(cleared.State(clearedUnits[i]).Command, Is.EqualTo(1));
            }
            TestContext.Out.WriteLine("PAIR,actors=4,blockers=12,grid=12x20/open/cardinal,dt=1/30,steps=360,click=6:15,spacing=0.9,seed=none");
            TraceBlockingWorld(blocked, blockedUnits, blockedRecovery, initial, goals, "Blocked");
            TraceBlockingWorld(cleared, clearedUnits, clearedRecovery, initial, goals, "Cleared");
        }

        private static Entity[] PrepareBlockingWorld(Simulation rig, bool blocked, out UnitNavigationRecoverySystem recovery)
        {
            var units = new Entity[BlockingActorCount + BlockingUnitCount];
            recovery = ConfigureFullRoutePipeline(rig, units);
            recovery.ObserveRecovery = true;
            rig.Navigation.ObserveCapacity = true;
            rig.Commands.ConfigureFormation(default);
            Assert.That(rig.Navigation.FlowEnabled, Is.False);
            for (int i = 0; i < units.Length; i++)
            {
                int blocker = i - BlockingActorCount;
                float2 position = i < BlockingActorCount
                    ? new float2(5.45f + i % 2 * 1.1f, 3.45f + i / 2 * 1.1f)
                    : blocked ? new float2(.5f + blocker, 8) : new float2(blocker < 6 ? .5f : 11.5f, 5 + blocker % 6);
                units[i] = rig.Add(position);
                rig.Manager.SetComponentEnabled<UnitSelected>(units[i], i < BlockingActorCount);
                for (int j = 0; j < i; j++)
                    Assert.That(math.distance(position, rig.Position(units[j])), Is.GreaterThanOrEqualTo(.7f));
            }
            rig.Step(units);
            return units;
        }

        private static void TraceBlockingWorld(Simulation rig, Entity[] units, UnitNavigationRecoverySystem recovery,
            float2[] initial, float2[] goals, string label)
        {
            var observer = rig.TestWorld.GetExistingSystemManaged<PrototypeMovementObserver>();
            var best = new float[BlockingActorCount];
            var lastProgress = new int[BlockingActorCount];
            var longest = new int[BlockingActorCount];
            var firstStagnation = new int[BlockingActorCount];
            var firstRoute = new int[BlockingActorCount];
            var maxCursor = new int[BlockingActorCount];
            var positions = new float2[units.Length];
            bool eventSeen = false;
            int eventStep = 0;
            recovery.RecoveryObserved = entry =>
            {
                eventSeen = true;
                TestContext.Out.WriteLine($"F2,{label},{eventStep},{entry.Unit},{entry.Request},{entry.Phase},{entry.Outcome},{entry.Expanded}");
            };
            float minMovement = float.PositiveInfinity, minOverlap = float.PositiveInfinity;
            int finalApproach = 0;
            for (int i = 0; i < BlockingActorCount; i++)
            {
                best[i] = math.distance(initial[i], goals[i]);
                firstStagnation[i] = firstRoute[i] = -1;
                TestContext.Out.WriteLine(FormattableString.Invariant(
                    $"INPUT,{label},{i + 1},{initial[i].x},{initial[i].y},{goals[i].x},{goals[i].y}"));
            }
            for (int step = 0; step < BlockingWindow; step++)
            {
                eventStep = step;
                if (step > 0) rig.Step(units);
                for (int i = 0; i < units.Length; i++)
                {
                    positions[i] = rig.Position(units[i]);
                    for (int j = 0; j < i; j++)
                    {
                        minMovement = math.min(minMovement, math.distance(observer.Positions[i], observer.Positions[j]));
                        minOverlap = math.min(minOverlap, math.distance(positions[i], positions[j]));
                    }
                    if (i >= BlockingActorCount)
                        Assert.That(rig.Manager.IsComponentEnabled<UnitMoveTarget>(units[i]), Is.False);
                }
                for (int i = 0; i < BlockingActorCount; i++)
                {
                    var nav = rig.State(units[i]);
                    bool owns = rig.Navigation.OwnsRoute(nav);
                    if (owns && firstRoute[i] < 0) firstRoute[i] = step;
                    maxCursor[i] = math.max(maxCursor[i], nav.Cursor);
                    if (nav.Status == NavigationMoveStatus.FinalApproach) finalApproach |= 1 << i;
                    float distance = math.distance(positions[i], goals[i]);
                    if (best[i] - distance >= .05f)
                    {
                        best[i] = distance;
                        lastProgress[i] = step;
                    }
                    if (firstRoute[i] >= 0 && nav.Status != NavigationMoveStatus.Arrived)
                    {
                        int idle = step - math.max(lastProgress[i], firstRoute[i]);
                        longest[i] = math.max(longest[i], idle);
                        if (idle >= 30 && firstStagnation[i] < 0) firstStagnation[i] = step;
                    }
                    int neighbor = -1;
                    float neighborDistance = float.PositiveInfinity;
                    for (int j = BlockingActorCount; j < positions.Length; j++)
                    {
                        float distanceToBlocker = math.distance(positions[i], positions[j]);
                        if (distanceToBlocker >= neighborDistance) continue;
                        neighbor = j + 1;
                        neighborDistance = distanceToBlocker;
                    }
                    string waypoint = rig.Navigation.TryGetRouteCell(nav, nav.Cursor + 1, out var cell) ? $"{cell.x}:{cell.y}" : "NA";
                    if (step % 6 == 0 || eventSeen || step == BlockingWindow - 1)
                        TestContext.Out.WriteLine(FormattableString.Invariant(
                            $"TRACE,{label},{step},{i + 1},{positions[i].x:F5},{positions[i].y:F5},{observer.Positions[i].x:F5},{observer.Positions[i].y:F5},{nav.Status},{nav.Cursor},{(owns ? nav.Count - nav.Cursor - 1 : -1)},{waypoint},{nav.Steering.x:F5},{nav.Steering.y:F5},{distance:F5},{nav.Recovery.Phase},{nav.Recovery.Outcome},{neighbor},{neighborDistance:F5}"));
                }
                eventSeen = false;
                if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
            }
            int arrived = 0;
            for (int i = 0; i < BlockingActorCount; i++)
            {
                if (rig.Manager.GetComponentData<UnitArrivalState>(units[i]).Status == ArrivalStatus.OriginalCompleted) arrived++;
                var nav = rig.State(units[i]);
                TestContext.Out.WriteLine(FormattableString.Invariant(
                    $"UNIT_END,{label},{i + 1},route={firstRoute[i]},cursor={maxCursor[i]},net={math.distance(initial[i], positions[i]):F5},bestGain={math.distance(initial[i], goals[i]) - best[i]:F5},remaining={math.distance(positions[i], goals[i]):F5},stagnationStep={firstStagnation[i]},longestSteps={longest[i]},status={nav.Status}"));
            }
            Assert.That(firstRoute, Has.All.GreaterThanOrEqualTo(0));
            Assert.That(minMovement, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(minOverlap, Is.GreaterThanOrEqualTo(.69998f));
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"RESULT,{label},arrived={arrived},finalApproach={math.countbits((uint)finalApproach)},minMovement={minMovement:F6},minOverlap={minOverlap:F6},invalid=0,started={recovery.SearchesStarted},found={recovery.SearchesFound},failed={recovery.ObservedFailures}"));
            recovery.RecoveryObserved = null;
        }

        [TestCase(64, false, false)]
        [TestCase(65, false, false)]
        [TestCase(64, true, false)]
        [TestCase(64, false, true)]
        public void CapacityMechanismSnapshotBoundary(int neighbors, bool rejectQuery, bool invalidStart)
        {
            const float diameter = .7f;
            float radius = NavigationLocalDetourSearch.OccupancyRadius + diameter;
            float2 origin = new float2(16.5f);
            using var graph = OpenGrid(36, 36, (x, z) => !invalidStart || x != 16 || z != 16);
            using var world = new World("F2 snapshot boundary");
            var spatial = world.GetOrCreateSystemManaged<UnitSpatialGridSystem>();
            if (rejectQuery) spatial.SetCellSize(.1f);

            // Fill from the outside to keep the center open while constructing a legal dense capture.
            var candidates = new List<float2>();
            for (int y = -5; y <= 5; y++)
            for (int x = -5; x <= 5; x++)
            {
                float2 offset = new float2(x, y) * .8f;
                if ((x != 0 || y != 0) && math.length(offset) < radius - .01f) candidates.Add(offset);
            }
            candidates.Sort((a, b) =>
            {
                int distance = math.lengthsq(b).CompareTo(math.lengthsq(a));
                if (distance != 0) return distance;
                int x = a.x.CompareTo(b.x);
                return x != 0 ? x : a.y.CompareTo(b.y);
            });
            Assert.That(candidates.Count, Is.GreaterThanOrEqualTo(neighbors));
            Entity Add(float2 position)
            {
                Entity entity = world.EntityManager.CreateEntity(typeof(UnitTag), typeof(LocalTransform));
                world.EntityManager.SetComponentData(entity, LocalTransform.FromPosition(position.x, 0, position.y));
                return entity;
            }
            Entity self = Add(origin);
            float minGap = float.PositiveInfinity;
            for (int i = 0; i < neighbors; i++)
            {
                Add(origin + candidates[i]);
                minGap = math.min(minGap, math.length(candidates[i]));
                for (int j = 0; j < i; j++)
                    minGap = math.min(minGap, math.distance(candidates[i], candidates[j]));
            }
            Assert.That(minGap, Is.GreaterThanOrEqualTo(diameter));
            spatial.Update();
            var snapshot = spatial.GetSnapshot();
            snapshot.Build.Complete();
            int enumerated = 0;
            bool query = snapshot.Grid.TryQuery(origin, radius, self, out var enumeration);
            if (query)
                while (enumeration.MoveNext(out _)) enumerated++;
            Assert.That(query, Is.EqualTo(!rejectQuery));
            Assert.That(enumerated, Is.EqualTo(query ? neighbors : 0));

            using var workspace = new NavigationLocalDetourSearch.Workspace();
            var route = new FixedList128Bytes<int2>();
            for (int x = 16; x <= 23; x++) route.Add(new int2(x, 16));
            workspace.Schedule(graph, snapshot, self, origin, diameter, route, new float2(23.5f, 16.5f), false);
            var result = workspace.Collect();
            var countField = typeof(NavigationLocalDetourSearch.Workspace)
                .GetField("_neighborCount", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(countField, Is.Not.Null);
            // Read the completed capture's sentinel without changing the production API or job.
            int captured = ((NativeReference<int>)countField.GetValue(workspace)).Value;
            bool captureFailed = !query || neighbors > NavigationLocalDetourSearch.NeighborLimit;
            Assert.That(captured, Is.EqualTo(captureFailed ? -1 : neighbors));
            if (captureFailed)
            {
                Assert.That(result.Outcome, Is.EqualTo(LocalDetourOutcome.SnapshotUnavailable));
                Assert.That(result.Expanded, Is.Zero);
            }
            else if (invalidStart)
            {
                Assert.That(result.Outcome, Is.EqualTo(LocalDetourOutcome.NoFeasiblePath));
                Assert.That(result.Expanded, Is.Zero);
            }
            else
            {
                Assert.That(result.Outcome, Is.Not.EqualTo(LocalDetourOutcome.SnapshotUnavailable));
                Assert.That(result.Expanded, Is.GreaterThan(0));
            }
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"SNAPSHOT,N{neighbors},query={query},enumerated={enumerated},captured={captured},origin=16.5:16.5,radius={radius:F6},minGap={minGap:F6},cell={snapshot.Grid.CellSize},reason={(rejectQuery ? "query_cell_limit" : captureFailed ? "capture_overflow" : invalidStart ? "invalid_graph_start" : "valid_capture")},outcome={result.Outcome},expanded={result.Expanded}"));
        }
    }
}
#endif
