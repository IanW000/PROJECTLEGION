using System;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed class RtsSharedFlowBenchmarkTests
    {
        private const int Repeats = 5;
        private const int Side = 64;
        private const int RetainedNodesPerRoute = 512;
        private const uint Seed = 8831;
        private const float Delta = .05f;

        [TestCase(100, 1)]
        [TestCase(100, 4)]
        [TestCase(100, 8)]
        [TestCase(100, 100)]
        [TestCase(1000, 1)]
        [TestCase(1000, 4)]
        [TestCase(1000, 8)]
        [TestCase(1000, 1000)]
        public void PlanningMatrix(int count, int destinations) => MeasurePlanning(count, destinations, Side, Repeats);

        [TestCase(5000, 1, 64, 5)]
        [TestCase(5000, 4, 64, 5)]
        [TestCase(5000, 8, 64, 5)]
        [TestCase(10000, 1, 64, 5)]
        [TestCase(10000, 4, 64, 5)]
        [TestCase(10000, 8, 64, 5)]
        [TestCase(5000, 5000, 128, 1)]
        [TestCase(10000, 10000, 128, 1)]
        [TestCase(10000, 1, 128, 3)]
        public void LargePlanningMatrix(int count, int destinations, int side, int repeats) =>
            MeasurePlanning(count, destinations, side, repeats);

        [TestCase(5000, 1)]
        [TestCase(10000, 1)]
        [TestCase(10000, 32)]
        public void LargePlanningComponentCheck(int count, int destinations) =>
            MeasurePlanning(count, destinations, Side, 1);

        private static void MeasurePlanning(int count, int destinations, int side, int repeats)
        {
            using var first = RtsNavigationFlowFieldTests.MakeGraph(side, "weighted");
            using var second = RtsNavigationFlowFieldTests.MakeGraph(side, "weighted");
            using var warmup = new NavigationPathScheduler(2, 32L * 1024 * 1024, 128, 32, 128);
            using var builder = new NavigationFlowFieldBuilder(side * side);
            int retainedRoutes = count <= 1000 ? count : UnitNavigationSystem.RouteSlots;
            using var routes = new NativeArray<int>(retainedRoutes * RetainedNodesPerRoute, Allocator.Persistent);
            var starts = new int2[count];
            var goals = new int2[destinations];
            var costs = new double[count];
            var comparison = new double[count];
            var random = new Unity.Mathematics.Random(Seed);
            int minDistance = int.MaxValue, maxDistance = 0;
            for (int i = 0; i < destinations; i++) goals[i] = Destination(i, side);
            for (int i = 0; i < count; i++)
            {
                starts[i] = new int2(random.NextInt(0, 16), random.NextInt(0, side));
                int distance = math.csum(math.abs(starts[i] - goals[i % destinations]));
                minDistance = math.min(minDistance, distance);
                maxDistance = math.max(maxDistance, distance);
            }
            TestContext.WriteLine($"M3_INPUT,{count},{destinations},{side},{Seed},{minDistance},{maxDistance},{JobsUtility.JobWorkerCount}");
            ReportInput("planning", first, starts, goals, repeats);

            warmup.SetGrid(first);
            AStarBatch(first, warmup, routes, starts, goals, costs, 1);
            warmup.Dispose();
            using (RtsNavigationFlowFieldTests.Build(builder, first, goals[0], true)) { }
            for (int repeat = 0; repeat < repeats; repeat++)
            {
                var grid = repeat % 2 == 0 ? first : second;
                var replacement = repeat % 2 == 0 ? second : first;
                if (repeat % 2 == 0)
                {
                    RunAStar(grid, replacement, repeat);
                    RunFlow(grid, replacement, repeat);
                }
                else
                {
                    RunFlow(grid, replacement, repeat);
                    RunAStar(grid, replacement, repeat);
                }
                for (int i = 0; i < count; i++)
                    Assert.That(comparison[i], Is.EqualTo(costs[i]).Within(1e-12 * Math.Max(1, costs[i])));
            }

            void RunAStar(NavigationGrid grid, NavigationGrid replacement, int repeat)
            {
                using var astar = new NavigationPathScheduler(2, 32L * 1024 * 1024, 128, 32, 128);
                astar.SetGrid(grid);
                var cold = AStarBatch(grid, astar, routes, starts, goals, costs, count);
                Print("L1", "AStar", "cold", count, destinations, repeat, cold);
                long begin = Stopwatch.GetTimestamp();
                double checksum = 0;
                for (int i = 0; i < retainedRoutes; i++) checksum += routes[i * RetainedNodesPerRoute + 1];
                double elapsed = Ms(Stopwatch.GetTimestamp() - begin);
                Assert.That(checksum, Is.Positive);
                Print("L1", "AStar", "warm-retained-route", count, destinations, repeat,
                    new Sample { Output = retainedRoutes, Wall = elapsed, Payload = cold.Payload });
                astar.SetGrid(replacement);
                Print("L1", "AStar", "rebuild", count, destinations, repeat,
                    AStarBatch(replacement, astar, routes, starts, goals, costs, count));
            }

            void RunFlow(NavigationGrid grid, NavigationGrid replacement, int repeat)
            {
                if (destinations <= 8)
                {
                    using var cache = new NavigationFlowFieldCache();
                    var handles = new FlowFieldHandle[destinations];
                    cache.SetGrid(grid);
                    Print("L1", "Flow", "cold", count, destinations, repeat,
                        CachedBatch(grid, cache, handles, starts, goals, comparison));
                    long begin = Stopwatch.GetTimestamp();
                    int warm = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (cache.Acquire(goals[i % destinations], out var handle) == FlowFieldStatus.Ready &&
                            cache.TryGetReady(handle, out var view) == FlowFieldStatus.Ready &&
                            view.Query(starts[i], out _, out _) == NavigationFlowState.Direction) warm++;
                        cache.Release(handle);
                    }
                    double elapsed = Ms(Stopwatch.GetTimestamp() - begin);
                    Assert.That(warm, Is.EqualTo(count));
                    Print("L1", "Flow", "warm-cache", count, destinations, repeat,
                        new Sample { Output = warm, Wall = elapsed, Payload = cache.PayloadBytes });
                    cache.SetGrid(replacement);
                    Print("L1", "Flow", "rebuild", count, destinations, repeat,
                        CachedBatch(replacement, cache, handles, starts, goals, comparison));
                }
                else
                {
                    Print("L1", "Flow", "cold-streamed", count, destinations, repeat,
                        StreamFields(grid, builder, starts, goals, comparison));
                    Print("L1", "Flow", "rebuild-streamed", count, destinations, repeat,
                        StreamFields(replacement, builder, starts, goals, comparison));
                }
            }
        }

        private struct Sample
        {
            internal int Output, Work, Wait;
            internal long Payload, Peak, Garbage;
            internal double Wall, Main, Worker, Queue, AfterDispatch;
            internal double Pump, Consume;
        }

        private static Sample AStarBatch(NavigationGrid grid, NavigationPathScheduler scheduler, NativeArray<int> routes,
            int2[] starts, int2[] goals, double[] costs, int count)
        {
            using var marker = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "Navigation.AStar.Search");
            long before = marker.Valid ? marker.CurrentValue : 0;
            long garbage = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp(), main = 0, queued = 0, after = 0, pumps = 0, consume = 0;
            int submitted = 0, completed = 0, wait = 0;
            while (completed < count)
            {
                long pump = Stopwatch.GetTimestamp();
                while (submitted < count)
                {
                    if (scheduler.Submit(starts[submitted], goals[submitted % goals.Length], out _, submitted) != NavigationSubmit.Accepted)
                    {
                        wait++;
                        break;
                    }
                    submitted++;
                }
                long tick = Stopwatch.GetTimestamp();
                scheduler.Tick(2, 24, 4096);
                long consumeStart = Stopwatch.GetTimestamp();
                pumps += consumeStart - tick;
                while (scheduler.TryTake(out var result))
                {
                    int routeIndex = result.Tag % (routes.Length / RetainedNodesPerRoute);
                    var route = routes.GetSubArray(routeIndex * RetainedNodesPerRoute, RetainedNodesPerRoute);
                    if (result.Status != NavigationCompletionStatus.SearchFinished ||
                        result.Path.Status != NavigationPathStatus.Success ||
                        !scheduler.CopyPath(result.Handle, route) ||
                        !grid.AsReadOnly().Cell(route[0]).Equals(starts[result.Tag]) ||
                        !grid.AsReadOnly().Cell(route[result.Path.PathCount - 1]).Equals(goals[result.Tag % goals.Length]))
                        Assert.Fail("A* failed to provide the matching complete route.");
                    costs[result.Tag] = result.Path.Cost;
                    queued += result.QueuedTicks;
                    after += result.LatencyTicks - result.QueuedTicks;
                    scheduler.Release(result.Handle);
                    completed++;
                }
                consume += Stopwatch.GetTimestamp() - consumeStart;
                main += Stopwatch.GetTimestamp() - pump;
                if (Ms(Stopwatch.GetTimestamp() - begin) > 60000) Assert.Fail("A* batch timeout.");
                Thread.Yield();
            }
            return new Sample
            {
                Output = completed, Work = submitted, Wait = wait, Wall = Ms(Stopwatch.GetTimestamp() - begin),
                Main = Ms(main), Worker = MarkerMs(marker, before), Queue = Ms(queued) / count,
                AfterDispatch = Ms(after) / count, Payload = scheduler.PayloadBytes + 4L * routes.Length,
                Peak = scheduler.PeakPayloadBytes + 4L * routes.Length, Garbage = GC.GetAllocatedBytesForCurrentThread() - garbage,
                Pump = Ms(pumps), Consume = Ms(consume)
            };
        }

        private static Sample CachedBatch(NavigationGrid grid, NavigationFlowFieldCache cache, FlowFieldHandle[] handles,
            int2[] starts, int2[] goals, double[] costs)
        {
            using var integration = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "Navigation.Flow.Integration");
            using var direction = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "Navigation.Flow.Direction");
            long beforeI = integration.Valid ? integration.CurrentValue : 0;
            long beforeD = direction.Valid ? direction.CurrentValue : 0;
            int builds = cache.Builds;
            var dispatched = new long[goals.Length];
            long queued = 0, dispatchToReady = 0, pumps = 0, consume = 0;
            long garbage = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp();
            for (int i = 0; i < starts.Length; i++)
            {
                var status = cache.Acquire(goals[i % goals.Length], out handles[i % goals.Length]);
                if (status != FlowFieldStatus.Queued) Assert.Fail("Expected a cold queued reference.");
            }
            long main = Stopwatch.GetTimestamp() - begin;
            int next = 0;
            while (next < goals.Length)
            {
                long pump = Stopwatch.GetTimestamp();
                cache.Tick();
                pumps += Stopwatch.GetTimestamp() - pump;
                int build = cache.Builds - builds - 1;
                if (build >= 0 && dispatched[build] == 0)
                {
                    dispatched[build] = Stopwatch.GetTimestamp();
                    queued += dispatched[build] - begin;
                }
                if (cache.TryGetReady(handles[next], out var view) == FlowFieldStatus.Ready)
                {
                    dispatchToReady += Stopwatch.GetTimestamp() - dispatched[next];
                    long sample = Stopwatch.GetTimestamp();
                    RecordCosts(grid, view, starts, goals, costs, next);
                    consume += Stopwatch.GetTimestamp() - sample;
                    next++;
                }
                main += Stopwatch.GetTimestamp() - pump;
                if (Ms(Stopwatch.GetTimestamp() - begin) > 60000) Assert.Fail("Flow cache timeout.");
                Thread.Yield();
            }
            for (int i = 0; i < starts.Length; i++) cache.Release(handles[i % goals.Length]);
            return new Sample
            {
                Output = starts.Length, Work = cache.Builds - builds, Wall = Ms(Stopwatch.GetTimestamp() - begin),
                Main = Ms(main), Worker = SumMarkers(integration, beforeI, direction, beforeD), Queue = Ms(queued) / goals.Length,
                AfterDispatch = Ms(dispatchToReady) / goals.Length, Payload = cache.PayloadBytes, Peak = cache.PeakPayloadBytes,
                Garbage = GC.GetAllocatedBytesForCurrentThread() - garbage, Pump = Ms(pumps), Consume = Ms(consume)
            };
        }

        private static Sample StreamFields(NavigationGrid grid, NavigationFlowFieldBuilder builder,
            int2[] starts, int2[] goals, double[] costs)
        {
            using var integration = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "Navigation.Flow.Integration");
            using var direction = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, "Navigation.Flow.Direction");
            long beforeI = integration.Valid ? integration.CurrentValue : 0;
            long beforeD = direction.Valid ? direction.CurrentValue : 0;
            long garbage = GC.GetAllocatedBytesForCurrentThread();
            long begin = Stopwatch.GetTimestamp(), main = 0, latency = 0, peak = 0, pumps = 0, consume = 0;
            for (int i = 0; i < goals.Length; i++)
            {
                long request = Stopwatch.GetTimestamp();
                if (builder.Begin(grid, goals[i], true) != NavigationFlowBuildStatus.Success) Assert.Fail("Flow dispatch failed.");
                long dispatch = Stopwatch.GetTimestamp() - request;
                main += dispatch;
                pumps += dispatch;
                while (!builder.IsCompleted)
                {
                    if (Ms(Stopwatch.GetTimestamp() - request) > 15000) Assert.Fail("Flow job timeout.");
                    Thread.Yield();
                }
                long publish = Stopwatch.GetTimestamp();
                latency += publish - request;
                if (!builder.TryFinish(grid, out var status, out var field) || status != NavigationFlowBuildStatus.Success)
                    Assert.Fail("Flow publish failed.");
                long sample = Stopwatch.GetTimestamp();
                pumps += sample - publish;
                using (field)
                {
                    if (!field.TryGetView(grid, out var view)) Assert.Fail("Missing published view.");
                    RecordCosts(grid, view, starts, goals, costs, i);
                    peak = Math.Max(peak, builder.PayloadBytes + field.PayloadBytes);
                }
                consume += Stopwatch.GetTimestamp() - sample;
                main += Stopwatch.GetTimestamp() - publish;
            }
            return new Sample
            {
                Output = starts.Length, Work = goals.Length, Wall = Ms(Stopwatch.GetTimestamp() - begin),
                Main = Ms(main), Worker = SumMarkers(integration, beforeI, direction, beforeD), Queue = 0,
                AfterDispatch = Ms(latency) / goals.Length, Payload = builder.PayloadBytes, Peak = peak,
                Garbage = GC.GetAllocatedBytesForCurrentThread() - garbage, Pump = Ms(pumps), Consume = Ms(consume)
            };
        }

        private static void RecordCosts(NavigationGrid grid, NavigationFlowView view,
            int2[] starts, int2[] goals, double[] costs, int goal)
        {
            for (int i = goal; i < starts.Length; i += goals.Length)
            {
                if (view.Query(starts[i], out var next, out costs[i]) != NavigationFlowState.Direction)
                    Assert.Fail("Missing flow output.");
                bool legal = false;
                for (int direction = 0; direction < 8; direction++)
                    if (grid.TryGetNeighbor(starts[i], direction, out var neighbor, out _) && neighbor.Equals(next))
                        legal = true;
                if (!legal) Assert.Fail("Flow returned an illegal directed edge.");
            }
        }

        private static double MarkerMs(ProfilerRecorder recorder, long before) =>
            recorder.Valid && recorder.CurrentValue > before ? (recorder.CurrentValue - before) * 1e-6 : -1;

        private static double SumMarkers(ProfilerRecorder first, long beforeFirst, ProfilerRecorder second, long beforeSecond)
        {
            double a = MarkerMs(first, beforeFirst);
            double b = MarkerMs(second, beforeSecond);
            return a < 0 || b < 0 ? -1 : a + b;
        }

        private static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;

        private static int2 Destination(int index, int side) => new int2(48 + index % (side - 48), index / (side - 48));

        private static void ReportInput(string layer, NavigationGrid grid, int2[] starts, int2[] goals, int repeats)
        {
            int walkable = 0, edgeCount = 0;
            var graph = grid.AsReadOnly();
            for (int index = 0; index < grid.Size.x * grid.Size.y; index++)
            {
                if (!graph.IsWalkable(graph.Cell(index))) continue;
                walkable++;
                for (int direction = 0; direction < 8; direction++)
                    if (graph.TryGetNeighbor(index, direction, out _, out _)) edgeCount++;
            }
            var distances = new int[starts.Length];
            for (int i = 0; i < starts.Length; i++) distances[i] = math.csum(math.abs(starts[i] - goals[i % goals.Length]));
            Array.Sort(distances);
            int p95 = distances[(int)Math.Ceiling(.95 * distances.Length) - 1];
            TestContext.WriteLine($"M4_INPUT,{layer},{grid.Size.x},{grid.Size.y},{walkable},{edgeCount},{starts.Length},{goals.Length},{repeats},{distances[0]},{distances[distances.Length / 2]},{p95},{distances[distances.Length - 1]}");
        }

        [TestCase(100, 1)]
        [TestCase(100, 4)]
        [TestCase(100, 8)]
        [TestCase(100, 100)]
        [TestCase(1000, 1)]
        [TestCase(1000, 4)]
        [TestCase(1000, 8)]
        [TestCase(1000, 1000)]
        public void RuntimeFollowingMatrix(int count, int destinations) => MeasureFollowing(count, destinations, Side, Repeats);

        [TestCase(5000, 1, 64, 5)]
        [TestCase(5000, 4, 64, 5)]
        [TestCase(5000, 8, 64, 5)]
        [TestCase(10000, 1, 64, 5)]
        [TestCase(10000, 4, 64, 5)]
        [TestCase(10000, 8, 64, 5)]
        [TestCase(5000, 5000, 128, 1)]
        [TestCase(10000, 10000, 128, 1)]
        [TestCase(128, 1, 64, 5)]
        public void LargeRuntimeFollowingMatrix(int count, int destinations, int side, int repeats) =>
            MeasureFollowing(count, destinations, side, repeats);

        private static void MeasureFollowing(int count, int destinations, int side, int repeats)
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(side, "weighted");
            var starts = new int2[count];
            var goals = new int2[destinations];
            for (int i = 0; i < count; i++) Assert.That(grid.TryWorldToCell(SamplePosition(i), out starts[i]), Is.True);
            for (int i = 0; i < destinations; i++) goals[i] = Destination(i, side);
            ReportInput("following", grid, starts, goals, repeats);
            for (int repeat = 0; repeat < repeats; repeat++)
            for (int mode = 0; mode < 2; mode++)
            {
                bool flow = (repeat + mode) % 2 != 0;
                using var rig = new RuntimeWorld(grid, flow, false, false);
                var units = AddUnits(rig, count, destinations, 0, side);
                // At large N, admitting consumers spans more updates than the steady-state warmup.
                if (flow && destinations <= 8 && count > 1000)
                {
                    for (int admission = 0; admission < 1000 && rig.Navigation.Following != count; admission++)
                        rig.Step();
                    Assert.That(rig.Navigation.Following, Is.EqualTo(count), "Flow admission must finish before warmup.");
                }
                rig.Warm();
                var timing = new double[600];
                int valid = 0;
                long garbage = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < timing.Length; i++)
                {
                    timing[i] = rig.Step();
                    valid += rig.Navigation.Following;
                }
                garbage = GC.GetAllocatedBytesForCurrentThread() - garbage;
                int violations = 0;
                foreach (var unit in units)
                {
                    var state = rig.State(unit);
                    if (state.CanMove && !state.MovementConstraint.Allows(rig.Position(unit), state.Steering)) violations++;
                }
                rig.Report("L2", flow, count, destinations, repeat, timing, valid, garbage, units, -1, violations);
                Assert.That(violations, Is.Zero);
                int expected = flow ? (destinations <= 8 ? count : 8) : math.min(UnitNavigationSystem.RouteSlots, count);
                Assert.That(rig.Navigation.Following, Is.EqualTo(expected), "Expected actual ready workload at the end of sampling.");
                if (flow && destinations <= 8 && count > 1000)
                    Assert.That(valid, Is.EqualTo(count * timing.Length));
            }
        }

        [TestCase(5000)]
        [TestCase(10000)]
        public void CapacityMatchedSamplingCohorts(int count)
        {
            const int steps = 32;
            const int capacity = UnitNavigationSystem.RouteSlots;
            int cohorts = (count + capacity - 1) / capacity;
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(Side, "weighted");
            var goal = Destination(0, Side);
            var starts = new int2[count];
            for (int i = 0; i < starts.Length; i++)
                Assert.That(grid.TryWorldToCell(SamplePosition(i), out starts[i]), Is.True);
            ReportInput("cohort-sampling", grid, starts, new[] { goal }, 1);
            var times = new[] { new double[cohorts * steps], new double[cohorts * steps] };
            var valid = new int[2];
            var gc = new long[2];
            var flowPeak = new long[2];
            for (int cohort = 0; cohort < cohorts; cohort++)
            for (int mode = 0; mode < 2; mode++)
            {
                int backend = (cohort + mode) % 2;
                using var rig = new RuntimeWorld(grid, backend == 1, false, false);
                int first = cohort * capacity;
                int size = Math.Min(capacity, count - first);
                var units = new Entity[size];
                for (int i = 0; i < size; i++)
                {
                    units[i] = rig.Add(SamplePosition(first + i), 0);
                    rig.Target(units[i], (float2)goal + .5f);
                }
                rig.Warm();
                for (int admission = 0; admission < 120 && rig.Navigation.Following != size; admission++)
                {
                    Thread.Sleep(1);
                    rig.Step();
                }
                Assert.That(rig.Navigation.Following, Is.EqualTo(size), "Each cohort must be ready before sampling.");
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int step = 0; step < steps; step++)
                {
                    times[backend][cohort * steps + step] = rig.Step();
                    valid[backend] += rig.Navigation.Following;
                }
                gc[backend] += GC.GetAllocatedBytesForCurrentThread() - before;
                flowPeak[backend] = Math.Max(flowPeak[backend], rig.Navigation.FlowCache?.PeakPayloadBytes ?? 0);
                foreach (var unit in units)
                {
                    var state = rig.State(unit);
                    Assert.That(state.CanMove && state.MovementConstraint.Allows(rig.Position(unit), state.Steering), Is.True);
                }
            }
            for (int backend = 0; backend < 2; backend++)
            {
                Assert.That(valid[backend], Is.EqualTo(count * steps));
                var timings = times[backend];
                Array.Sort(timings);
                double p95 = timings[(int)Math.Ceiling(timings.Length * .95) - 1];
                TestContext.WriteLine(FormattableString.Invariant(
                    $"M4_COHORT,{count},{(backend == 1 ? "Flow" : "AStar")},{cohorts},{steps},{valid[backend]},{timings[0]:F6},{timings[timings.Length / 2]:F6},{p95:F6},{timings[timings.Length - 1]:F6},{flowPeak[backend]},{gc[backend]}"));
            }
        }

        [Test]
        public void MovementAndFullGameplayMatrix()
        {
            using var grid = RtsNavigationFlowFieldTests.MakeGraph(Side, "weighted");
            using var replacement = RtsNavigationFlowFieldTests.MakeGraph(Side, "weighted");
            for (int repeat = 0; repeat < Repeats; repeat++)
            {
                for (int mode = 0; mode < 2; mode++)
                {
                    bool flow = (repeat + mode) % 2 != 0;
                    MeasureMovement(grid, flow, false, repeat);
                    MeasureGameplay(grid, replacement, flow, repeat);
                }
                MeasureMovement(grid, false, true, repeat);
            }
        }

        private static void MeasureMovement(NavigationGrid grid, bool flow, bool recovery, int repeat)
        {
            using var rig = new RuntimeWorld(grid, flow, true, recovery);
            const int count = 100, destinations = 8;
            var units = AddUnits(rig, count, destinations, 0);
            rig.Warm();
            foreach (var unit in units)
                rig.Manager.SetComponentData(unit, new UnitStats { MovementSpeed = .4f });
            MeasureSteps(rig, recovery ? "L3-recovery" : "L3", flow, repeat, units, destinations);
        }

        private static void MeasureGameplay(NavigationGrid grid, NavigationGrid replacement, bool flow, int repeat)
        {
            using var rig = new RuntimeWorld(grid, flow, true, !flow);
            var units = new Entity[100];
            for (int i = 0; i < units.Length; i++)
                units[i] = rig.Add(new float2(13.5f + i % 10 * 1.1f, 26.5f + i / 10 * .8f), 1);
            rig.Command(new float2(26.5f, 7.5f));
            rig.Step();
            var actual = new System.Collections.Generic.HashSet<int2>();
            foreach (var unit in units)
            {
                var arrival = rig.Manager.GetComponentData<UnitArrivalState>(unit);
                Assert.That(grid.TryWorldToCell(arrival.OriginalSlot, out var cell), Is.True);
                actual.Add(cell);
            }
            MeasureSteps(rig, "L4", flow, repeat, units, actual.Count);
            ulong oldCommand = rig.State(units[0]).Command;
            rig.Command(new float2(40.5f, 40.5f));
            rig.Step();
            Assert.That(rig.State(units[0]).Command, Is.Not.EqualTo(oldCommand));
            var before = rig.Position(units[0]);
            rig.Navigation.Configure(true, replacement);
            rig.Step();
            Assert.That(rig.State(units[0]).CanMove, Is.False);
            Assert.That(rig.Position(units[0]), Is.EqualTo(before));
        }

        private static void MeasureSteps(RuntimeWorld rig, string layer, bool flow, int repeat, Entity[] units, int destinations)
        {
            var elapsed = new double[600];
            var previous = new float2[units.Length];
            var actual = new float2[units.Length];
            double nav = 0;
            float minimum = float.PositiveInfinity;
            int valid = 0, violations = 0, longest = 0;
            long garbage = 0;
            var idle = new int[units.Length];
            string[] names = { "RTS.Movement.Apply", "RTS.SpatialGrid.Build", "RTS.Overlap.Build", "RTS.Overlap.Calculate", "RTS.Overlap.Apply" };
            var recorders = new ProfilerRecorder[names.Length];
            var markers = new long[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                recorders[i] = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, names[i]);
                markers[i] = recorders[i].Valid ? recorders[i].CurrentValue : 0;
            }
            for (int i = 0; i < units.Length; i++) previous[i] = rig.Position(units[i]);
            try
            {
                for (int frame = 0; frame < elapsed.Length; frame++)
                {
                    long allocated = GC.GetAllocatedBytesForCurrentThread();
                    elapsed[frame] = rig.Step();
                    garbage += GC.GetAllocatedBytesForCurrentThread() - allocated;
                    nav += rig.Navigation.LastUpdateMilliseconds;
                    valid += rig.Navigation.Following;
                    for (int i = 0; i < units.Length; i++)
                    {
                        actual[i] = rig.Position(units[i]);
                        var state = rig.State(units[i]);
                        bool moved = !actual[i].Equals(previous[i]);
                        if (moved && !state.MovementConstraint.Allows(previous[i], actual[i])) violations++;
                        idle[i] = !moved && rig.Manager.IsComponentEnabled<UnitMoveTarget>(units[i]) ? idle[i] + 1 : 0;
                        longest = Math.Max(longest, idle[i]);
                        previous[i] = actual[i];
                        for (int j = 0; j < i; j++) minimum = math.min(minimum, math.distance(actual[j], actual[i]));
                    }
                }
                rig.Report(layer, flow, units.Length, destinations, repeat, elapsed, valid, garbage, units, minimum, violations);
                TestContext.WriteLine(FormattableString.Invariant(
                    $"M3_MOVEMENT,{layer},{flow},{repeat},{nav / elapsed.Length:F6},{longest * Delta:F3},{MarkerMs(recorders[0], markers[0]):F6},{MarkerMs(recorders[1], markers[1]):F6},{MarkerMs(recorders[2], markers[2]):F6},{MarkerMs(recorders[3], markers[3]):F6},{MarkerMs(recorders[4], markers[4]):F6}"));
                Assert.That(minimum, Is.GreaterThanOrEqualTo(.69998f));
                Assert.That(violations, Is.Zero);
            }
            finally
            {
                foreach (var recorder in recorders) recorder.Dispose();
            }
        }

        private static float2 SamplePosition(int index) =>
            new float2(1.5f + index % 32 * 1.1f, 1.5f + index % 1024 / 32 * 1.1f);

        private static Entity[] AddUnits(RuntimeWorld rig, int count, int destinations, float speed, int side = Side)
        {
            var units = new Entity[count];
            for (int i = 0; i < count; i++)
            {
                units[i] = rig.Add(SamplePosition(i), speed);
                rig.Target(units[i], (float2)Destination(i % destinations, side) + .5f);
            }
            return units;
        }

        private sealed class RuntimeWorld : IDisposable
        {
            private readonly World _world = new World("M3 benchmark");
            private readonly SimulationSystemGroup _group;
            private readonly UnitMoveCommandSystem _commands;
            private readonly bool _simulate;
            private int _frame, _created;
            internal EntityManager Manager => _world.EntityManager;
            internal readonly UnitNavigationSystem Navigation;

            internal RuntimeWorld(NavigationGrid grid, bool flow, bool simulate, bool recovery)
            {
                _simulate = simulate;
                _group = _world.GetOrCreateSystemManaged<SimulationSystemGroup>();
                Add<UnitSpawnSystem>();
                _commands = Add<UnitMoveCommandSystem>();
                Navigation = Add<UnitNavigationSystem>();
                if (simulate)
                {
                    Add<UnitSpatialGridSystem>();
                    if (recovery) Add<UnitNavigationRecoverySystem>();
                    Add<UnitArrivalSystem>();
                    Add<UnitWaitingProbeSystem>();
                    Add<UnitMovementSystem>();
                    Add<UnitOverlapResolutionSystem>();
                    Add<UnitStuckDetectionSystem>();
                    Add<TransformSystemGroup>();
                }
                if (simulate) _group.SortSystems();
                Navigation.ConfigureFlowBackend(flow);
                Navigation.Configure(true, grid);
                Step();
            }

            private T Add<T>() where T : ComponentSystemBase
            {
                var system = _world.GetOrCreateSystemManaged<T>();
                if (_simulate) _group.AddSystemToUpdateList(system);
                return system;
            }

            internal Entity Add(float2 position, float speed)
            {
                var unit = Manager.CreateEntity(typeof(UnitTag), typeof(UnitSelected), typeof(UnitId),
                    typeof(UnitStats), typeof(UnitMoveTarget), typeof(UnitNavigationState), typeof(UnitMovementProgress),
                    typeof(UnitArrivalState), typeof(UnitAvoidanceVelocity), typeof(LocalTransform), typeof(UnitOverlapCorrection));
                Manager.SetComponentData(unit, new UnitId { Value = (ulong)++_created });
                Manager.SetComponentData(unit, new UnitStats { MovementSpeed = speed });
                Manager.SetComponentData(unit, LocalTransform.FromPosition(new float3(position.x, 0, position.y)));
                Manager.SetComponentEnabled<UnitMoveTarget>(unit, false);
                return unit;
            }

            internal void Target(Entity unit, float2 destination)
            {
                Manager.SetComponentData(unit, new UnitNavigationState { ModeVersion = Navigation.ModeVersion });
                Manager.SetComponentData(unit, new UnitMoveTarget { DestinationXZ = destination });
                Manager.SetComponentEnabled<UnitMoveTarget>(unit, true);
            }

            internal void Command(float2 target) => _commands.IssueMove(target);
            internal float2 Position(Entity unit) => Manager.GetComponentData<LocalTransform>(unit).Position.xz;
            internal UnitNavigationState State(Entity unit) => Manager.GetComponentData<UnitNavigationState>(unit);

            internal double Step()
            {
                _world.SetTime(new TimeData(++_frame * (double)Delta, Delta));
                long begin = Stopwatch.GetTimestamp();
                if (_simulate) _group.Update();
                else Navigation.Update();
                Manager.CompleteAllTrackedJobs();
                double elapsed = Ms(Stopwatch.GetTimestamp() - begin);
                return _simulate ? elapsed : Navigation.LastUpdateMilliseconds;
            }

            internal void Warm()
            {
                for (int i = 0; i < 120; i++)
                {
                    Step();
                    if (i < 60) Thread.Sleep(1);
                }
            }

            internal void Report(string layer, bool flow, int count, int destinations, int repeat,
                double[] timing, int valid, long garbage, Entity[] units, float minimum, int violations)
            {
                int ready = 0, waiting = 0, refused = 0, failed = 0, arrived = 0, exact = 0, withoutHandle = 0;
                foreach (var unit in units)
                {
                    var state = State(unit);
                    if (state.CanMove) ready++;
                    else if (state.Status == NavigationMoveStatus.CapacityExceeded) refused++;
                    else if (state.Failed) failed++;
                    else if (state.Status == NavigationMoveStatus.Arrived) arrived++;
                    else
                    {
                        waiting++;
                        if (flow && state.Flow.Field.Version == 0) withoutHandle++;
                    }
                    var arrival = Manager.GetComponentData<UnitArrivalState>(unit);
                    if (arrival.Status == ArrivalStatus.OriginalCompleted && Position(unit).Equals(arrival.OriginalSlot)) exact++;
                }
                Array.Sort(timing);
                var cache = Navigation.FlowCache;
                double p95 = timing[(int)Math.Ceiling(timing.Length * .95) - 1];
                TestContext.WriteLine(FormattableString.Invariant(
                    $"M3_RUNTIME,{layer},{flow},{count},{destinations},{repeat},{timing.Length},{timing[0]:F6},{timing[timing.Length / 2]:F6},{p95:F6},{timing[timing.Length - 1]:F6},{valid},{ready},{waiting},{refused},{failed},{arrived},{exact},{Navigation.Submitted},{cache?.Builds ?? 0},{Navigation.RouteBytes},{cache?.PayloadBytes ?? 0},{cache?.PeakPayloadBytes ?? 0},{garbage},{minimum:F6},{violations},{withoutHandle}"));
            }

            public void Dispose() => _world.Dispose();
        }

        private static void Print(string layer, string backend, string mode, int count, int destinations, int repeat, Sample s) =>
            TestContext.WriteLine(FormattableString.Invariant(
                $"M3_PLAN,{layer},{backend},{mode},{count},{destinations},{repeat},{s.Output},{s.Work},{s.Wait},{s.Wall:F6},{s.Main:F6},{s.Worker:F6},{s.Queue:F6},{s.AfterDispatch:F6},{s.Payload},{s.Peak},{s.Garbage},{s.Pump:F6},{s.Consume:F6}"));
    }
}
