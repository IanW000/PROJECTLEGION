#if UNITY_EDITOR
using System;
using System.Threading;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed partial class RtsUnitNavigationTests
    {
        private const float RouteTraceDelta = 1f / 30;
        private static readonly int[] TracedUnits = { 4, 5, 7, 8, 9 };

        [TestCase(false)]
        [TestCase(true)]
        public void CompareHistoricalAndFullRouteProgression(bool full)
        {
            for (int run = 1; run <= 3; run++)
                CompareRouteProgression(full, run);
        }

        [TestCase("Off")]
        [TestCase("Performance")]
        [TestCase("Diagnostic")]
        public void FullPipelineRecoveryObservationControl(string observation)
        {
            CompareRouteProgression(true, 1, observation);
        }

        private static void CompareRouteProgression(bool full, int run, string observation = null)
        {
            using var direct = new Simulation(OpenGrid(48, 36, (_, _) => true), false);
            using var rig = new Simulation(OpenGrid(48, 36, (x, z) => z != 16 || x < 16 || x > 30),
                true, sortSystems: full);
            var units = new Entity[10];
            var previous = new float2[units.Length];
            var samples = new RouteTrace[units.Length];
            var recovery = full ? ConfigureFullRoutePipeline(rig, units) : null;
            GameplayBenchmarkRunner.RecoveryEventBuffer events = null;
            if (observation is "Performance" or "Diagnostic")
            {
                rig.Navigation.ObserveCapacity = true;
                recovery.ObserveRecovery = true;
                if (observation == "Diagnostic")
                {
                    events = new GameplayBenchmarkRunner.RecoveryEventBuffer(4096);
                    recovery.RecoveryObserved = entry => events.Add(new GameplayBenchmarkRunner.RecoverySample { Event = entry });
                }
            }
            var observer = full ? rig.TestWorld.GetExistingSystemManaged<PrototypeMovementObserver>() : null;
            for (int i = 0; i < units.Length; i++)
            {
                previous[i] = new float2(13.5f + i * 1.1f, 26.5f);
                units[i] = rig.Add(previous[i]);
                direct.Add(previous[i]);
                samples[i].Best = float.PositiveInfinity;
                samples[i].LastProgress = -1;
                samples[i].FirstPause = -1;
                samples[i].Cursor = -1;
            }

            for (int step = 0; step < 4; step++)
            {
                rig.Step();
                direct.Step();
            }

            string mode = full ? "full" : "historical";
            TestContext.Out.WriteLine($"RUN {mode} run={run} units=10 dt=1/30 maxSteps=1480 spacing=0.9 " +
                "goal=(26.5,7.5) grid=48x36 cardinal wall=z16:x16..30 backend=AStar Flow=false FinalHandoff=false hints=false");
            if (!full)
                TestContext.Out.WriteLine("ORDER Spawn > MoveCommand > Navigation > SpatialGrid > Movement > Overlap(disabled)");
            rig.Command(new float2(26.5f, 7.5f));
            direct.Command(new float2(26.5f, 7.5f));
            var positions = new float2[units.Length];
            float minNet = float.PositiveInfinity, minApply = float.PositiveInfinity;
            float diameter = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            int steps = 0;
            for (; steps < 1480; steps++)
            {
                if (steps < 80)
                {
                    rig.Step();
                    direct.Step();
                }
                else
                    rig.Step(units);

                for (int i = 0; i < units.Length; i++)
                {
                    positions[i] = rig.Position(units[i]);
                    for (int j = 0; j < i; j++)
                    {
                        minNet = math.min(minNet, math.distance(positions[i], positions[j]));
                        if (observer != null)
                            minApply = math.min(minApply, math.distance(observer.Positions[i], observer.Positions[j]));
                    }
                }

                foreach (int i in TracedUnits)
                {
                    Entity unit = units[i];
                    var nav = rig.State(unit);
                    var arrival = rig.Manager.GetComponentData<UnitArrivalState>(unit);
                    var movement = rig.Manager.GetComponentData<UnitMovementProgress>(unit);
                    var avoidance = rig.Manager.GetComponentData<UnitAvoidanceVelocity>(unit);
                    float2 position = positions[i], net = position - previous[i];
                    float2 applied = observer == null ? net : observer.Positions[i] - previous[i];
                    float2 requestedHeading = math.normalizesafe(
                        (nav.Recovery.OwnsSteering ? nav.Recovery.Target : nav.Steering) - previous[i]);
                    bool route = rig.Navigation.TryGetRouteCell(nav, nav.Cursor, out var from);
                    bool next = rig.Navigation.TryGetRouteCell(nav, nav.Cursor + 1, out var waypoint);
                    bool successor = rig.Navigation.TryGetRouteCell(nav, nav.Cursor + 2, out var afterWaypoint);
                    float2 center = next ? rig.Grid.Center(waypoint) : nav.Destination;
                    float waypointDistance = math.distance(position, center);
                    float distance = math.distance(position, arrival.OriginalSlot);
                    bool occupiedByEight = (i == 4 || i == 5) &&
                        math.distance(positions[7], arrival.OriginalSlot) < diameter;
                    float nearest = float.PositiveInfinity;
                    int neighbor = -1;
                    for (int j = 0; j < units.Length; j++)
                    {
                        if (i == j) continue;
                        float gap = math.distance(position, positions[j]);
                        if (gap >= nearest) continue;
                        nearest = gap;
                        neighbor = j + 1;
                    }
                    ref var sample = ref samples[i];
                    bool cursorChanged = nav.Cursor != sample.Cursor;
                    bool atWaypointCell = next && rig.Grid.TryWorldToCell(position, out var cell) && cell.Equals(waypoint);
                    bool canHandoff = next && successor && NavigationMovementConstraint.Create(rig.Grid, waypoint, afterWaypoint)
                        .Allows(position, rig.Grid.Center(afterWaypoint));
                    bool changed = cursorChanged || sample.SlotVersion != nav.SlotVersion || sample.Status != nav.Status ||
                        sample.Recovery != nav.Recovery.Phase || sample.Movement != movement.State ||
                        sample.Occupied != occupiedByEight || sample.Generation != nav.Generation;
                    if (arrival.HasCommand && sample.Best - distance >= .01f)
                    {
                        sample.Best = distance;
                        sample.LastProgress = steps;
                    }
                    if (arrival.HasCommand && nav.Status != NavigationMoveStatus.Arrived)
                    {
                        int pause = steps - sample.LastProgress;
                        if (pause >= 30 && sample.FirstPause < 0) sample.FirstPause = steps - 29;
                        sample.LongestPause = math.max(sample.LongestPause, pause);
                    }
                    if (route) sample.RouteSteps++;
                    if (occupiedByEight)
                    {
                        if (!sample.Occupied) sample.OccupancyEntries++;
                        sample.OccupancySteps++;
                    }
                    if (i == 7 && nav.Cursor == 33 && nav.Count == 36 && route)
                    {
                        sample.Cursor33Steps++;
                        if (atWaypointCell) sample.WaypointCellSteps++;
                        if (canHandoff) sample.HandoffSteps++;
                        sample.TravelAt33 += math.length(net);
                        sample.NearestWaypoint = sample.Cursor33Steps == 1 ? waypointDistance :
                            math.min(sample.NearestWaypoint, waypointDistance);
                        if (math.dot(net, sample.PreviousMovement) < -.000001f) sample.Reversals++;
                    }
                    if ((changed && i <= 7) || (i <= 7 && steps % 60 == 0) || steps == 1479)
                    {
                        int traceStep = steps;
                        TestContext.Out.WriteLine(FormattableString.Invariant($"TRACE {mode} run={run} step={traceStep} id={i + 1} pos={position} velocity={net / RouteTraceDelta} slot={arrival.OriginalSlot} slotDist={distance:F6} center={center} distWaypoint={waypointDistance:F6} ") +
                            FormattableString.Invariant($"steering={nav.Steering} heading={requestedHeading} avoidance={avoidance.Mode}/{avoidance.Velocity} retry={movement.RetryStep} applied={applied} net={net} route={route} cursor={nav.Cursor}/{nav.Count} from={from} waypoint={waypoint} next={afterWaypoint} inWaypoint={atWaypointCell} canHandoff={canHandoff} ") +
                            FormattableString.Invariant($"nav={nav.Status} arrival={arrival.Status} movement={movement.State}/{movement.Reason} recovery={nav.Recovery.Phase}/{nav.Recovery.Outcome} generation={nav.Generation} routeVersion={nav.SlotVersion} nearest={neighbor}:{nearest:F6} occupiedBy8={occupiedByEight}"));
                        if (i == 7)
                            TestContext.Out.WriteLine($"NEIGHBORS step={traceStep} 5={positions[4]} 6={positions[5]} 9={positions[8]} 10={positions[9]}");
                    }
                    sample.PreviousMovement = net;
                    sample.Cursor = nav.Cursor;
                    sample.Status = nav.Status;
                    sample.Recovery = nav.Recovery.Phase;
                    sample.Movement = movement.State;
                    if (occupiedByEight != sample.Occupied)
                        TestContext.Out.WriteLine($"OCCUPANCY {mode} run={run} step={steps} id={i + 1} occupiedBy8={occupiedByEight}");
                    sample.Occupied = occupiedByEight;
                    sample.Generation = nav.Generation;
                    sample.SlotVersion = nav.SlotVersion;
                }

                Array.Copy(positions, previous, units.Length);
                if (steps >= 80 && rig.Navigation.Arrived == units.Length)
                {
                    steps++;
                    break;
                }
                if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
            }

            int arrived = 0, original = 0;
            for (int i = 0; i < units.Length; i++)
            {
                var nav = rig.State(units[i]);
                var arrival = rig.Manager.GetComponentData<UnitArrivalState>(units[i]);
                if (nav.Status == NavigationMoveStatus.Arrived) arrived++;
                if (nav.Status == NavigationMoveStatus.Arrived && positions[i].Equals(arrival.OriginalSlot)) original++;
                var s = samples[i];
                TestContext.Out.WriteLine(FormattableString.Invariant($"END {mode} run={run} id={i + 1} pos={positions[i]} slot={arrival.OriginalSlot} distance={math.distance(positions[i], arrival.OriginalSlot):F6} cursor={nav.Cursor}/{nav.Count} nav={nav.Status} arrival={arrival.Status} routeSteps={s.RouteSteps} firstPause={s.FirstPause} maxPause={s.LongestPause} ") +
                    FormattableString.Invariant($"occupiedSteps={s.OccupancySteps} occupancyEntries={s.OccupancyEntries} cursor33Steps={s.Cursor33Steps} waypointCellSteps={s.WaypointCellSteps} handoffSteps={s.HandoffSteps} travelAt33={s.TravelAt33:F6} closestWaypoint={s.NearestWaypoint:F6} reversals={s.Reversals}"));
            }
            float minAtApply = full ? minApply : minNet;
            TestContext.Out.WriteLine(FormattableString.Invariant($"RESULT {mode} run={run} arrived={arrived}/10 original={original}/10 steps={steps} minApply={minAtApply:F6} minNet={minNet:F6} searches={recovery?.SearchesStarted ?? 0}"));
            Assert.That(minAtApply, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(minNet, Is.GreaterThanOrEqualTo(.69998f));
            if (observation == null) return;
            Assert.That(original, Is.EqualTo(9));
            Assert.That(rig.State(units[7]).Status, Is.EqualTo(NavigationMoveStatus.Arrived));
            Assert.That(recovery.SearchesStarted, Is.GreaterThan(0));
            if (observation == "Off") return;
            Assert.That(recovery.ObservedAcceptances, Is.GreaterThan(0));
            Assert.That(recovery.ObservedReattachments, Is.GreaterThan(0));
            Assert.That(recovery.SearchesFound, Is.GreaterThanOrEqualTo(recovery.ObservedAcceptances));
            if (events == null) return;
            Assert.That(events.Dropped, Is.Zero);
            ulong accepted = 0;
            for (int i = 0; i < events.Count; i++)
            {
                var entry = events.Samples[i].Event;
                if (entry.Entity != units[7]) continue;
                if (entry.Phase == UnitNavigationRecoverySystem.ObservedPhase.Accepted)
                    accepted = entry.Request;
                if (entry.Phase != UnitNavigationRecoverySystem.ObservedPhase.Reattached) continue;
                Assert.That(accepted, Is.Not.Zero);
                Assert.That(entry.Request, Is.EqualTo(accepted));
                return;
            }
            Assert.Fail("Unit 8 must emit a request-correlated reattachment.");
        }

        private static UnitNavigationRecoverySystem ConfigureFullRoutePipeline(Simulation rig, Entity[] units)
        {
            rig.ConfigureOccupancyOptions(7, RouteTraceDelta);
            var world = rig.TestWorld;
            var group = world.GetExistingSystemManaged<SimulationSystemGroup>();
            var recovery = world.GetOrCreateSystemManaged<UnitNavigationRecoverySystem>();
            Assert.That(recovery.FinalApproachEnabled, Is.False);
            var movement = world.GetExistingSystemManaged<UnitMovementSystem>();
            var observer = world.CreateSystemManaged<PrototypeMovementObserver>();
            observer.Units = units;
            observer.Positions = new float2[units.Length];
            group.AddSystemToUpdateList(recovery);
            group.AddSystemToUpdateList(observer);
            group.SortSystems();
            rig.AssertNavigationSystemOrder();
            using var order = group.GetAllSystems();
            var spine = new[] { world.GetExistingSystemManaged<UnitSpatialGridSystem>().SystemHandle,
                recovery.SystemHandle, rig.Arrival.SystemHandle,
                world.GetExistingSystemManaged<UnitWaitingProbeSystem>().SystemHandle, movement.SystemHandle,
                observer.SystemHandle, world.GetExistingSystemManaged<UnitOverlapResolutionSystem>().SystemHandle,
                world.GetExistingSystemManaged<UnitStuckDetectionSystem>().SystemHandle };
            int index = 0;
            foreach (var handle in order)
            {
                if (index < spine.Length && handle.Equals(spine[index])) index++;
                var system = world.GetExistingSystemManaged(world.Unmanaged.GetSystemTypeIndex(handle));
                TestContext.Out.WriteLine($"ORDER {system?.GetType().Name}");
            }
            Assert.That(index, Is.EqualTo(spine.Length));
            return recovery;
        }

        private struct RouteTrace
        {
            internal int Cursor, LastProgress, FirstPause, LongestPause, RouteSteps, OccupancySteps, OccupancyEntries;
            internal int Cursor33Steps, WaypointCellSteps, HandoffSteps, Reversals;
            internal float Best, TravelAt33, NearestWaypoint;
            internal float2 PreviousMovement;
            internal ulong SlotVersion;
            internal long Generation;
            internal bool Occupied;
            internal NavigationMoveStatus Status;
            internal NavigationRecoveryPhase Recovery;
            internal UnitMovementState Movement;
        }
    }
}
#endif
