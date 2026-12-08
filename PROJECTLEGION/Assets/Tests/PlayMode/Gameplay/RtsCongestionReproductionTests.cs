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
        private const float CongestionDelta = .05f;
        private const int CongestionSteps = 400;
        private const int WallRemovalStep = 45;

        [TestCase("Crossing")]
        [TestCase("LongWall")]
        [TestCase("FinalApproach")]
        public void CongestionReproduction(string scenario)
        {
            int failures = 0;
            for (int run = 1; run <= 5; run++)
                if (!RunCongestionCase(scenario, run)) failures++;
            Assert.That(failures, Is.Zero, "See per-run safety evidence.");
        }

        private static bool RunCongestionCase(string scenario, int run)
        {
            bool wall = scenario == "LongWall";
            bool crossing = scenario == "Crossing";
            using var opened = wall ? OpenGrid(24, 24, (_, _) => true) : null;
            using var rig = new Simulation(OpenGrid(24, 24,
                (x, z) => !wall || x != 11 || z < 3 || z > 20), true, sortSystems: true);
            rig.ConfigureOccupancyOptions(7, CongestionDelta);
            rig.AssertNavigationSystemOrder();
            var group = rig.TestWorld.GetExistingSystemManaged<SimulationSystemGroup>();
            var recovery = rig.TestWorld.GetOrCreateSystemManaged<UnitNavigationRecoverySystem>();
            var observer = rig.TestWorld.CreateSystemManaged<PrototypeMovementObserver>();
            group.AddSystemToUpdateList(recovery);
            group.AddSystemToUpdateList(observer);
            group.SortSystems();
            using (var order = group.GetAllSystems())
            {
                int recoveryIndex = -1;
                int observerIndex = -1;
                int movementIndex = -1;
                int overlapIndex = -1;
                for (int i = 0; i < order.Length; i++)
                {
                    if (order[i].Equals(recovery.SystemHandle)) recoveryIndex = i;
                    if (order[i].Equals(observer.SystemHandle)) observerIndex = i;
                    if (order[i].Equals(rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>().SystemHandle)) movementIndex = i;
                    if (order[i].Equals(rig.TestWorld.GetExistingSystemManaged<UnitOverlapResolutionSystem>().SystemHandle)) overlapIndex = i;
                }
                Assert.That(recoveryIndex >= 0 && recoveryIndex < movementIndex &&
                    movementIndex < observerIndex && observerIndex < overlapIndex, Is.True);
            }
            Assert.That(recovery.FinalApproachEnabled, Is.False);

            int movers = crossing ? 16 : wall ? 8 : 1;
            var units = new Entity[movers + (scenario == "FinalApproach" ? 4 : 0)];
            var positions = new float2[units.Length];
            var goal = new float2(12.9f, 12.9f);
            for (int i = 0; i < units.Length; i++)
            {
                if (crossing)
                    positions[i] = i < 8 ? new float2(3.5f + i % 2, 8.5f + i / 2) :
                        new float2(8.5f + (i - 8) / 2, 3.5f + i % 2);
                else if (wall)
                    positions[i] = new float2(6.5f + i % 2, 10.5f + i / 2);
                else
                    positions[i] = i == 0 ? new float2(12.05f, 12.05f) :
                        goal + new float2(i == 1 ? -.9f : i == 2 ? .9f : 0, i == 3 ? -.9f : i == 4 ? .9f : 0);
                units[i] = rig.Add(positions[i]);
            }

            observer.Units = units;
            observer.Positions = new float2[units.Length];
            if (crossing)
                SelectAndCommand(rig, units, 0, 8, new float2(19.5f, 10f));
            else
                SelectAndCommand(rig, units, 0, movers, wall ? new float2(17.5f, 12.5f) : goal);

            var samples = new CongestionSample[movers];
            var next = new float2[units.Length];
            float minimum = float.PositiveInfinity;
            float minimumAfterMovement = float.PositiveInfinity;
            int invalidated = 0;
            int beforeRemovalCrossings = 0;
            int firstCrossingAfterRemoval = -1;
            int violations = 0;
            int firstProgressAfterRemoval = -1;

            TestContext.Out.WriteLine($"INPUT {scenario} run={run} grid=24x24 cell=1 cardinal origin=0,0 dt=0.05 " +
                $"steps={CongestionSteps} commands={(crossing ? "0,1" : wall ? "0,46" : "0")} seed=none " +
                $"removal={(wall ? "45, blocked cells x=11 z=3..20" : "none")} AStar Flow=false FinalHandoff=false " +
                $"movers={movers} total={units.Length} localAvoidance=true overlap=true arrival=true formationSpacing=1");
            TestContext.Out.WriteLine(crossing ? "CLICKS 19.5,10 and 10,19.5" : wall ? "CLICKS 17.5,12.5" : "CLICKS 12.9,12.9");
            for (int i = 0; i < units.Length; i++)
                TestContext.Out.WriteLine(FormattableString.Invariant($"START unit={i + 1} x={positions[i].x:R} z={positions[i].y:R}"));

            for (int step = 0; step < CongestionSteps; step++)
            {
                if (crossing && step == 1)
                    SelectAndCommand(rig, units, 8, 8, new float2(10f, 19.5f));
                if (wall && step == WallRemovalStep)
                {
                    long previous = rig.Navigation.Generation;
                    rig.Navigation.Configure(true, opened);
                    Assert.That(rig.Navigation.Generation, Is.Not.EqualTo(previous));
                    TestContext.Out.WriteLine($"GRID step={step} generation={previous}->{rig.Navigation.Generation}");
                }
                if (wall && step == WallRemovalStep + 1)
                    SelectAndCommand(rig, units, 0, movers, new float2(17.5f, 12.5f));

                rig.Step();
                for (int i = 0; i < units.Length; i++)
                {
                    next[i] = rig.Position(units[i]);
                    var grid = wall && step >= WallRemovalStep ? opened : rig.Grid;
                    var view = grid.AsReadOnly();
                    if (!grid.TryWorldToCell(next[i], out var cell) || !view.IsWalkable(cell) ||
                        !grid.TryWorldToCell(observer.Positions[i], out var appliedCell) || !view.IsWalkable(appliedCell))
                        violations++;
                    for (int j = 0; j < i; j++)
                    {
                        minimum = math.min(minimum, math.distance(next[i], next[j]));
                        minimumAfterMovement = math.min(minimumAfterMovement,
                            math.distance(observer.Positions[i], observer.Positions[j]));
                    }
                    if (i >= movers)
                        continue;

                    var nav = rig.State(units[i]);
                    var arrival = rig.Manager.GetComponentData<UnitArrivalState>(units[i]);
                    var progress = rig.Manager.GetComponentData<UnitMovementProgress>(units[i]);
                    float move = math.distance(positions[i], observer.Positions[i]);
                    float net = math.distance(positions[i], next[i]);
                    if (wall && step == WallRemovalStep && nav.Status == NavigationMoveStatus.Invalidated)
                        invalidated++;
                    if (wall && positions[i].x < 12 && next[i].x >= 12)
                    {
                        if (step < WallRemovalStep) beforeRemovalCrossings++;
                        else if (firstCrossingAfterRemoval < 0) firstCrossingAfterRemoval = step;
                    }
                    if (wall && step > WallRemovalStep && firstProgressAfterRemoval < 0 && net > .001f)
                        firstProgressAfterRemoval = step;
                    samples[i].Record(step, nav, arrival, progress, math.distance(next[i], arrival.OriginalSlot), move, net);
                }
                Array.Copy(next, positions, next.Length);
                // Yield wall time to asynchronous planners without modifying simulation time.
                if (rig.Navigation.PendingCount > 0)
                    Thread.Sleep(1);
            }

            int arrived = 0;
            int stalled = 0;
            int maxStall = 0;
            for (int i = 0; i < movers; i++)
            {
                var nav = rig.State(units[i]);
                var arrival = rig.Manager.GetComponentData<UnitArrivalState>(units[i]);
                var sample = samples[i];
                if (nav.Status == NavigationMoveStatus.Arrived) arrived++;
                if (sample.StallSteps >= 20) stalled++;
                maxStall = math.max(maxStall, sample.LongestStall);
                TestContext.Out.WriteLine(FormattableString.Invariant($"UNIT id={i + 1} goal={arrival.OriginalSlot.x:R},{arrival.OriginalSlot.y:R} ") +
                    FormattableString.Invariant($"position={positions[i].x:F3},{positions[i].y:F3} d0={sample.InitialDistance:F3} ") +
                    FormattableString.Invariant($"dEnd={math.distance(positions[i], arrival.OriginalSlot):F3} move={sample.Movement:F3} netPath={sample.Net:F3} ") +
                    FormattableString.Invariant($"nav={nav.Status} arrival={arrival.Status} cursor={nav.Cursor}/{nav.Count} ") +
                    FormattableString.Invariant($"routeSlot={nav.Slot} routeSteps={sample.RouteSteps} firstRoute={sample.FirstRoute - 1} ") +
                    FormattableString.Invariant($"movement={sample.Progress.State}/{sample.Progress.Reason} probes={sample.Progress.ProbeCount} ") +
                    FormattableString.Invariant($"congestionSteps={sample.CongestionSteps} finalCongestionSteps={sample.FinalCongestionSteps} ") +
                    FormattableString.Invariant($"recovery={nav.Recovery.Phase}/{nav.Recovery.Outcome} noReattachTransitions={sample.NoReattachTransitions} ") +
                    FormattableString.Invariant($"stallSteps={sample.StallSteps} maxStallSteps={sample.LongestStall}"));
            }
            bool safe = minimum >= .69998f && minimumAfterMovement >= .69998f && violations == 0;
            TestContext.Out.WriteLine(FormattableString.Invariant($"RESULT {scenario} run={run} safety={(safe ? "PASS" : "FAIL")} arrived={arrived}/{movers} ") +
                FormattableString.Invariant($"stalled={stalled} maxStallSeconds={maxStall * CongestionDelta:F2} minAfterMovement={minimumAfterMovement:F6} ") +
                FormattableString.Invariant($"minAfterOverlap={minimum:F6} invalidCellSamples={violations} steps={CongestionSteps} ") +
                FormattableString.Invariant($"invalidatedOnRemoval={invalidated} crossingsBeforeRemoval={beforeRemovalCrossings} ") +
                FormattableString.Invariant($"firstCrossingAfterRemoval={firstCrossingAfterRemoval} firstMotionAfterRemoval={firstProgressAfterRemoval}"));
            // Arrival and stalls are observations; safety failures fail the fixture.
            return safe;
        }



        private static void SelectAndCommand(Simulation rig, Entity[] units, int first, int count, float2 goal)
        {
            for (int i = 0; i < units.Length; i++)
                rig.Manager.SetComponentEnabled<UnitSelected>(units[i], i >= first && i < first + count);
            rig.Command(new float3(goal.x, 0, goal.y), 1);
        }

        private struct CongestionSample
        {
            internal float InitialDistance, Movement, Net;
            internal int StallSteps, LongestStall, RouteSteps, FirstRoute, CongestionSteps, FinalCongestionSteps, NoReattachTransitions;
            internal UnitMovementProgress Progress;
            private float _best;
            private uint _commandVersion;
            private LocalDetourOutcome _lastOutcome;

            internal void Record(int step, UnitNavigationState nav, UnitArrivalState arrival,
                UnitMovementProgress progress, float distance, float movement, float net)
            {
                Movement += movement;
                Net += net;
                Progress = progress;
                if (nav.Count > 0)
                {
                    RouteSteps++;
                    if (FirstRoute == 0) FirstRoute = step + 1;
                }
                if (nav.Recovery.Outcome == LocalDetourOutcome.NoReattach && _lastOutcome != nav.Recovery.Outcome)
                    NoReattachTransitions++;
                _lastOutcome = nav.Recovery.Outcome;
                if (progress.Reason == UnitBlockReason.Congestion)
                {
                    CongestionSteps++;
                    if (nav.Final) FinalCongestionSteps++;
                }
                if (!arrival.HasCommand)
                    return;
                if (_commandVersion != arrival.CommandVersion)
                {
                    if (_commandVersion == 0) InitialDistance = distance;
                    _commandVersion = arrival.CommandVersion;
                    _best = distance;
                    StallSteps = 0;
                }
                if (nav.Status == NavigationMoveStatus.Arrived || _best - distance >= .01f)
                {
                    _best = distance;
                    StallSteps = 0;
                }
                else
                    LongestStall = math.max(LongestStall, ++StallSteps);
            }
        }
    }
}
#endif
