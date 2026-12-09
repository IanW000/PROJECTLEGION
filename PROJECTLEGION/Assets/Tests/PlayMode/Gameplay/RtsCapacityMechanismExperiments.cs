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

        [TestCase(false)]
        [TestCase(true)]
        public void CapacityMechanismPairedBlocking(bool recapture)
        {
            using var blocked = new Simulation(OpenGrid(12, 20, (_, _) => true), true, local: true, sortSystems: true);
            using var cleared = new Simulation(OpenGrid(12, 20, (_, _) => true), true, local: true, sortSystems: true);
            var blockedUnits = PrepareBlockingWorld(blocked, true, out var blockedRecovery);
            var clearedUnits = PrepareBlockingWorld(cleared, false, out var clearedRecovery);
            Assert.That(blockedRecovery.ConservativeSnapshotRecaptureEnabled, Is.False);
            Assert.That(clearedRecovery.ConservativeSnapshotRecaptureEnabled, Is.False);
            blockedRecovery.ConservativeSnapshotRecaptureEnabled = recapture;
            clearedRecovery.ConservativeSnapshotRecaptureEnabled = recapture;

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
            TestContext.Out.WriteLine($"PAIR,recapture={recapture},actors=4,blockers=12,grid=12x20/open/cardinal,dt=1/30,steps=360,click=6:15,spacing=0.9,seed=none");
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

        [TestCase(64, false, false, false, false, false)]
        [TestCase(65, false, false, false, false, false)]
        [TestCase(64, true, false, false, false, false)]
        [TestCase(64, false, true, false, false, false)]
        [TestCase(65, false, false, true, false, false)]
        [TestCase(65, false, false, true, false, true)]
        [TestCase(65, false, false, true, true, false)]
        [TestCase(65, true, false, true, false, false)]
        [TestCase(64, false, false, true, false, false)]
        public void CapacityMechanismSnapshotBoundary(int neighbors, bool rejectQuery, bool invalidStart,
            bool recapture = false, bool allRelevant = false, bool reverse = false)
        {
            const float diameter = .7f;
            float radius = NavigationLocalDetourSearch.OccupancyRadius + diameter;
            float2 origin = new float2(16.5f);
            using var graph = OpenGrid(36, 36, (x, z) => !invalidStart || x != 16 || z != 16);
            using var world = new World("F2 snapshot boundary");
            var spatial = world.GetOrCreateSystemManaged<UnitSpatialGridSystem>();
            if (rejectQuery) spatial.SetCellSize(.1f);

            var candidates = RecaptureNeighbors(origin, neighbors, allRelevant);
            if (reverse) candidates.Reverse();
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
            workspace.Schedule(graph, snapshot, self, origin, diameter, route, new float2(23.5f, 16.5f), false,
                conservativeRecapture: recapture);
            var result = workspace.Collect();
            var countField = typeof(NavigationLocalDetourSearch.Workspace)
                .GetField("_neighborCount", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(countField, Is.Not.Null);
            // Read the completed capture's sentinel without changing the production API or job.
            int captured = ((NativeReference<int>)countField.GetValue(workspace)).Value;
            bool captureFailed = !query || neighbors > NavigationLocalDetourSearch.NeighborLimit && (!recapture || allRelevant);
            var evidence = workspace.LastCapture;
            Assert.That(evidence.Recaptures, Is.EqualTo(recapture && query && neighbors > 64 ? 1 : 0));
            Assert.That(evidence.FilterOverflow, Is.EqualTo(recapture && allRelevant));
            Assert.That(captured, Is.EqualTo(captureFailed ? -1 : neighbors - evidence.Excluded));
            if (recapture && !captureFailed && neighbors > 64)
            {
                Assert.That(evidence.Excluded, Is.GreaterThan(0));
                Assert.That(result.Outcome, Is.EqualTo(LocalDetourOutcome.Found));
                VerifyReferencePath(origin, result.Path, candidates);
            }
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
            TestContext.Out.WriteLine($"CAPTURE,flag={recapture},reverse={reverse},first={evidence.FirstEnumerated},candidates={evidence.FirstCandidates},passes={evidence.Recaptures},second={evidence.SecondEnumerated},secondCandidates={evidence.SecondCandidates},retained={evidence.Retained},excluded={evidence.Excluded},overflow={evidence.FilterOverflow}");
            if (!invalidStart && !reverse) RecordRecaptureCost(workspace, graph, snapshot, self, origin, route, recapture);
        }

        private static void RecordRecaptureCost(NavigationLocalDetourSearch.Workspace workspace,
            NavigationGrid graph, UnitSpatialGridSystem.Snapshot snapshot, Entity self, float2 origin,
            FixedList128Bytes<int2> route, bool recapture)
        {
            const int warmup = 8, samples = 32;
            var times = new double[samples];
            var managed = new long[samples];
            for (int i = -warmup; i < samples; i++)
            {
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                workspace.Schedule(graph, snapshot, self, origin, .7f, route, new float2(23.5f, 16.5f), false,
                    conservativeRecapture: recapture);
                workspace.Collect();
                long end = System.Diagnostics.Stopwatch.GetTimestamp();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                if (i < 0) continue;
                times[i] = (end - start) * 1e6 / System.Diagnostics.Stopwatch.Frequency;
                managed[i] = allocated;
            }
            Array.Sort(times);
            Array.Sort(managed);
            int workspaceBytes = (int)NavigationLocalDetourSearch.Workspace.PayloadBytes;
            int evidenceBytes = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<NavigationLocalDetourSearch.CaptureEvidence>();
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"RECAPTURE_COST,warmup={warmup},n={samples},scheduleToCollectUsMin={times[0]:F3},p50={times[15]:F3},p95={times[30]:F3},max={times[31]:F3},managedMedian={managed[15]},managedMax={managed[31]},workspacePayload={workspaceBytes},extraEvidencePayload={evidenceBytes}"));
        }

        private static List<float2> RecaptureNeighbors(float2 origin, int count, bool allRelevant)
        {
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, .7f, out var region), Is.True);
            var positions = new List<float2>();
            for (int y = -5; y <= 5; y++)
            for (int x = -5; x <= 5; x++)
            {
                float2 offset = new float2(x, y) * .8f;
                if ((x == 0 && y == 0) || math.length(offset) >= NavigationLocalDetourSearch.OccupancyRadius + .69f)
                    continue;
                if (!allRelevant || !region.CanExclude(origin + offset)) positions.Add(offset);
            }
            positions.Sort((a, b) =>
            {
                int distance = math.lengthsq(b).CompareTo(math.lengthsq(a));
                if (distance != 0) return distance;
                int x = a.x.CompareTo(b.x);
                return x != 0 ? x : a.y.CompareTo(b.y);
            });
            Assert.That(positions.Count, Is.GreaterThanOrEqualTo(count));
            positions.RemoveRange(count, positions.Count - count);
            return positions;
        }

        private static void VerifyReferencePath(float2 origin, FixedList512Bytes<float2> path, List<float2> offsets)
        {
            Assert.That(path.Length, Is.GreaterThan(0));
            float2 from = origin;
            foreach (float2 to in path)
            {
                foreach (float2 offset in offsets)
                {
                    double2 relative = (double2)from - (origin + offset);
                    double2 step = (double2)to - from;
                    double length = math.lengthsq(step);
                    double projection = math.dot(relative, step);
                    double along = length > 0 ? math.clamp(-projection / length, 0d, 1d) : 0;
                    Assert.That(math.length(relative + step * along), Is.GreaterThanOrEqualTo(.69998));
                }
                from = to;
            }
        }

        [Test]
        public void RecaptureRegionRetainsBoundaryAndRejectsUnprovedDomains()
        {
            float2 origin = new float2(16.5f);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, .7f, out var region), Is.True);
            Assert.That(region.Contains(origin + new float2(2.4f)), Is.True);
            Assert.That(region.Contains(origin + new float2(2.42f)), Is.False);
            Assert.That(region.CanExclude(origin + new float2(3.22f, 0)), Is.False);
            Assert.That(region.CanExclude(origin + new float2(3.24f, 0)), Is.True);
            Assert.That(region.CanExclude(origin + new float2(2.98f)), Is.False);
            Assert.That(region.CanExclude(origin + new float2(3.00f)), Is.True);
            Assert.That(region.CanExclude(new float2(float.NaN)), Is.False);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(new float2(1001), .7f, out _), Is.False);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, 2.01f, out _), Is.False);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, 0, out _), Is.False);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, float.NaN, out _), Is.False);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, float.PositiveInfinity, out _), Is.False);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(new float2(float.NaN), .7f, out _), Is.False);

            // Exercise a map-edge request and compare full and filtered geometry on all in-grid lattice edges.
            float2 edgeOrigin = new float2(.5f, 3.5f);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(edgeOrigin, .7f, out var edgeRegion), Is.True);
            var full = RecaptureNeighbors(edgeOrigin, 65, false).ConvertAll(p => edgeOrigin + p);
            full.RemoveAll(p => math.any(p < 0));
            var filtered = full.FindAll(p => !edgeRegion.CanExclude(p));
            Assert.That(filtered.Count, Is.LessThan(full.Count));
            int edges = 0;
            for (int z = -12; z <= 12; z++)
            for (int x = -12; x <= 12; x++)
            {
                float2 from = edgeOrigin + new float2(x, z) * .2f;
                if (math.any(from < 0)) continue;
                for (int dir = 0; dir < 8; dir++)
                {
                    float2 to = from + (float2)NavigationGrid.Offset(dir) * .2f;
                    if (math.any(to < 0) || !edgeRegion.Contains(to)) continue;
                    Assert.That(ReferenceClear(full, from, to), Is.EqualTo(ReferenceClear(filtered, from, to)));
                    float2 step = LocalAvoidance.ClampLength(to - from, UnitNavigationRecoverySystem.StepLimit);
                    Assert.That(ReferenceClip(full, from, step), Is.EqualTo(ReferenceClip(filtered, from, step)));
                    edges++;
                }
            }
            TestContext.Out.WriteLine($"RECAPTURE_REFERENCE,edges={edges},full={full.Count},retained={filtered.Count}");

            static bool ReferenceClear(List<float2> positions, float2 from, float2 to)
            {
                double2 step = (double2)to - from;
                foreach (float2 position in positions)
                {
                    double2 offset = (double2)from - position;
                    double dot = math.dot(offset, step);
                    double closest = math.clamp(-dot / math.lengthsq(step), 0d, 1d);
                    if (math.lengthsq(offset + step * closest) < .7 * .7 &&
                        !(dot >= 0 && math.lengthsq(offset) < .7 * .7))
                        return false;
                }
                return true;
            }

            static double ReferenceClip(List<float2> positions, float2 point, float2 step)
            {
                double fraction = 1;
                foreach (float2 position in positions)
                {
                    double2 offset = (double2)point - position;
                    double distance = math.length(offset);
                    if (distance <= 0) continue;
                    double approach = -math.dot(offset, (double2)step) / distance;
                    if (approach > 0) fraction = math.min(fraction, math.max(0d, distance - .7) / (2 * approach));
                }
                return fraction;
            }
        }

        [TestCase(.02f, 0f)]
        [TestCase(.7f, -1000f)]
        [TestCase(2f, 1000f)]
        public void RecaptureThresholdBracketsMatchCompleteReference(float diameter, float coordinate)
        {
            float2 origin = new float2(coordinate);
            Assert.That(NavigationLocalDetourSearch.RecaptureRegion.TryCreate(origin, diameter, out var region), Is.True);
            float halfWidth = NavigationLocalDetourSearch.Extent * NavigationLocalDetourSearch.Spacing;
            double maximum = (double)(coordinate + halfWidth) + .01;
            double cutoff = (double)diameter + 2 * NavigationLocalDetourSearch.RecaptureRegion.MaximumClipLength + .01;
            double threshold = maximum + cutoff;
            // The classifier receives float coordinates. Bracket equality with representable values.
            float rounded = (float)threshold;
            float below = rounded <= threshold ? rounded : Adjacent(rounded, false);
            float above = rounded > threshold ? rounded : Adjacent(rounded, true);
            var complete = new[]
            {
                new float2(below, coordinate), new float2(above, coordinate),
                new float2((float)(maximum + cutoff / math.sqrt(2d) - .001)),
                new float2((float)(maximum + cutoff / math.sqrt(2d) + .001)),
                origin + new float2(halfWidth - .2f, halfWidth - .2f)
            };
            Assert.That(region.CanExclude(complete[0]), Is.False);
            Assert.That(region.CanExclude(complete[1]), Is.True);
            Assert.That(region.CanExclude(complete[2]), Is.False);
            Assert.That(region.CanExclude(complete[3]), Is.True);
            Assert.That(region.CanExclude(complete[4]), Is.False);
            if ((double)rounded == threshold) Assert.That(region.CanExclude(new float2(rounded, coordinate)), Is.False);

            var retained = Array.FindAll(complete, p => !region.CanExclude(p));
            float2 edge = origin + new float2(halfWidth, 0);
            float2 corner = origin + new float2(halfWidth);
            float2 diagonal = corner - new float2(.2f);
            foreach (var line in new[] { (edge - new float2(.2f, 0), edge), (diagonal, corner), (corner, diagonal) })
            {
                Assert.That(Clears(complete, line.Item1, line.Item2), Is.EqualTo(Clears(retained, line.Item1, line.Item2)));
                double2 direction = math.normalize((double2)line.Item2 - line.Item1);
                double2 step = direction * NavigationLocalDetourSearch.RecaptureRegion.MaximumClipLength;
                Assert.That(Clip(complete, line.Item1, step), Is.EqualTo(Clip(retained, line.Item1, step)));
                Assert.That(Clears(complete, line.Item2, line.Item2), Is.EqualTo(Clears(retained, line.Item2, line.Item2)));
            }
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"THRESHOLD,origin={coordinate},diameter={diameter},cutoff={cutoff:R},insideGap={threshold-below:R},outsideGap={above-threshold:R},retained={retained.Length}"));

            static float Adjacent(float value, bool up)
            {
                int bits = math.asint(value);
                return math.asfloat(bits + ((value >= 0) == up ? 1 : -1));
            }

            bool Clears(float2[] positions, float2 from, float2 to)
            {
                double2 step = (double2)to - from;
                double length = math.lengthsq(step);
                foreach (float2 p in positions)
                {
                    double2 offset = (double2)from - p;
                    double dot = math.dot(offset, step);
                    double along = length > 0 ? math.clamp(-dot / length, 0d, 1d) : 0;
                    if (math.lengthsq(offset + step * along) < (double)diameter * diameter &&
                        !(length > 0 && dot >= 0 && math.lengthsq(offset) < (double)diameter * diameter))
                        return false;
                }
                return true;
            }

            double Clip(float2[] positions, float2 from, double2 step)
            {
                double fraction = 1;
                foreach (float2 p in positions)
                {
                    double2 offset = (double2)from - p;
                    double distance = math.length(offset);
                    if (distance <= 0) continue;
                    double approach = -math.dot(offset, step) / distance;
                    if (approach > 0) fraction = math.min(fraction, math.max(0, distance - diameter) / (2 * approach));
                }
                return fraction;
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void RecaptureRuntimeUsesCurrentRequest(bool invalidate, bool invalidateGrid)
        {
            float2 origin = new float2(16.5f);
            using var rig = new Simulation(OpenGrid(36, 36, (_, _) => true), true, local: true, sortSystems: true);
            var units = new Entity[66];
            var recovery = ConfigureFullRoutePipeline(rig, units);
            Assert.That(recovery.ConservativeSnapshotRecaptureEnabled, Is.False);
            recovery.ConservativeSnapshotRecaptureEnabled = true;
            recovery.ObserveRecovery = true;
            var events = new List<UnitNavigationRecoverySystem.RecoveryEvent>();
            recovery.RecoveryObserved = events.Add;
            units[0] = rig.Add(origin);
            rig.Manager.SetComponentData(units[0], new UnitStats());
            var offsets = RecaptureNeighbors(origin, 64, false);
            offsets.Add(new float2(.8f, 0)); // Obstruct the ordinary eastbound segment, with a lateral exit.
            for (int i = 0; i < offsets.Count; i++)
            {
                Assert.That(math.length(offsets[i]), Is.GreaterThanOrEqualTo(.7f));
                for (int j = 0; j < i; j++)
                    Assert.That(math.distance(offsets[i], offsets[j]), Is.GreaterThanOrEqualTo(.7f));
                units[i + 1] = rig.Add(origin + offsets[i]);
                rig.Manager.SetComponentEnabled<UnitSelected>(units[i + 1], false);
            }
            rig.Command(new float2(23.5f, 16.5f));
            for (int i = 0; i < 120 && rig.State(units[0]).Status != NavigationMoveStatus.Following; i++)
            {
                rig.Step(units);
                Thread.Sleep(1);
            }
            var before = rig.State(units[0]);
            Assert.That(before.Status, Is.EqualTo(NavigationMoveStatus.Following));
            Assert.That(rig.Position(units[0]), Is.EqualTo(origin));

            // Seed one known stalled request. Dispatch, capture, attach, motion and rejoin use the live systems.
            var enqueue = typeof(UnitNavigationRecoverySystem).GetMethod("Enqueue", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(enqueue, Is.Not.Null);
            object[] arguments = { before, units[0], 0ul, rig.TestWorld.Time.ElapsedTime };
            enqueue.Invoke(recovery, arguments);
            rig.Manager.SetComponentData(units[0], (UnitNavigationState)arguments[0]);
            rig.Manager.SetComponentData(units[0], new UnitStats { MovementSpeed = 5 });
            rig.Step(units);
            Assert.That(recovery.SearchesStarted, Is.EqualTo(1));
            Assert.That(events[0].Phase, Is.EqualTo(UnitNavigationRecoverySystem.ObservedPhase.Started));
            ulong request = events[0].Request;
            if (invalidateGrid) rig.Grid.GateQueries();
            else if (invalidate) rig.Command(new float2(12.5f, 16.5f));
            var observer = rig.TestWorld.GetExistingSystemManaged<PrototypeMovementObserver>();
            float minApply = float.PositiveInfinity, minOverlap = float.PositiveInfinity, travel = 0;
            for (int step = 0; step < 180; step++)
            {
                float2 previous = rig.Position(units[0]);
                if (invalidateGrid) rig.Step();
                else rig.Step(units);
                float2 actual = rig.Position(units[0]);
                travel += math.distance(previous, actual);
                for (int i = 1; i < units.Length; i++)
                {
                    minApply = math.min(minApply, math.distance(observer.Positions[0], observer.Positions[i]));
                    minOverlap = math.min(minOverlap, math.distance(actual, rig.Position(units[i])));
                }
                if (invalidate ? recovery.DiscardedResults > 0 : recovery.ObservedReattachments > 0) break;
                Thread.Sleep(1);
            }
            Assert.That(minApply, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(minOverlap, Is.GreaterThanOrEqualTo(.69998f));
            if (invalidate)
            {
                Assert.That(recovery.DiscardedResults, Is.EqualTo(1));
                Assert.That(recovery.ObservedAcceptances, Is.Zero);
                Assert.That(recovery.ObservedReattachments, Is.Zero);
                Assert.That(events.Find(e => e.Phase == UnitNavigationRecoverySystem.ObservedPhase.Discarded).Request, Is.EqualTo(request));
            }
            else
            {
                Assert.That(recovery.SearchesFound, Is.EqualTo(1));
                Assert.That(recovery.ObservedAcceptances, Is.EqualTo(1));
                Assert.That(recovery.ObservedReattachments, Is.EqualTo(1));
                Assert.That(travel, Is.GreaterThan(.2f));
                var after = rig.State(units[0]);
                Assert.That(after.Cursor, Is.GreaterThan(before.Cursor));
                Assert.That(after.SlotVersion, Is.EqualTo(before.SlotVersion));
                Assert.That(after.Command, Is.EqualTo(before.Command));
                Assert.That(after.Generation, Is.EqualTo(before.Generation));
                Assert.That(after.TargetVersion, Is.EqualTo(before.TargetVersion));
                foreach (var entry in events) Assert.That(entry.Request, Is.EqualTo(request));
            }
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"RECAPTURE_RUNTIME,invalidate={invalidate},started={recovery.SearchesStarted},found={recovery.SearchesFound},accepted={recovery.ObservedAcceptances},reattached={recovery.ObservedReattachments},discarded={recovery.DiscardedResults},travel={travel:F6},minApply={minApply:F6},minOverlap={minOverlap:F6}"));
        }
    }
}
#endif
