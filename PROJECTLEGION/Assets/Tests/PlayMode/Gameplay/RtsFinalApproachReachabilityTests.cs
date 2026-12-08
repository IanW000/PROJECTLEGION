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
        private static readonly float2 ReachabilityStart = new float2(12.05f, 12.05f);
        private static readonly float2 ReachabilityGoal = new float2(12.9f, 12.9f);

        [TestCase("C0")]
        [TestCase("C1")]
        [TestCase("C2")]
        public void FinalApproachReachability(string scenario)
        {
            float diameter = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            float offset = scenario == "C2" ? 1.02f : .90f;
            var blockers = scenario == "C1"
                ? new[] { ReachabilityGoal + new float2(offset, 0), ReachabilityGoal - new float2(0, offset),
                    ReachabilityGoal + new float2(0, offset) }
                : new[] { ReachabilityGoal - new float2(offset, 0), ReachabilityGoal + new float2(offset, 0),
                    ReachabilityGoal - new float2(0, offset), ReachabilityGoal + new float2(0, offset) };

            Assert.That(MinimumClearance(ReachabilityStart, ReachabilityStart, blockers, out _), Is.GreaterThan(diameter));
            Assert.That(MinimumClearance(ReachabilityGoal, ReachabilityGoal, blockers, out _), Is.GreaterThan(diameter));
            if (scenario == "C0")
            {
                // The diamond perimeter lies entirely inside the union of forbidden disks.
                float edge = math.distance(blockers[0], blockers[2]);
                Assert.That(edge / 2, Is.LessThan(diameter));
                Assert.That(math.csum(math.abs(ReachabilityStart - ReachabilityGoal)), Is.GreaterThan(offset));
                TestContext.Out.WriteLine(FormattableString.Invariant($"GEOMETRY closed diamond edge={edge:F6} maxEdgeDistance={edge / 2:F6} diameter={diameter:F6}"));
            }
            else
            {
                float2 bend = scenario == "C1" ? new float2(11.8f, 12.9f) : ReachabilityStart;
                float clearance = math.min(MinimumClearance(ReachabilityStart, bend, blockers, out _),
                    MinimumClearance(bend, ReachabilityGoal, blockers, out _));
                Assert.That(clearance, Is.GreaterThan(diameter));
                TestContext.Out.WriteLine(FormattableString.Invariant($"GEOMETRY clear witness via={bend} minimumCenterDistance={clearance:F6} margin={clearance - diameter:F6}"));
            }

            int failures = 0;
            for (int run = 1; run <= 5; run++)
                if (!RunReachabilityTrial(scenario, run, blockers, diameter)) failures++;
            Assert.That(failures, Is.Zero, "See the independent safety checks for each trial.");
        }

        private static bool RunReachabilityTrial(string scenario, int run, float2[] blockers, float diameter)
        {
            using var rig = new Simulation(OpenGrid(24, 24, (_, _) => true), true, sortSystems: true);
            rig.ConfigureOccupancyOptions(7, CongestionDelta);
            rig.AssertNavigationSystemOrder();
            var world = rig.TestWorld;
            var group = world.GetExistingSystemManaged<SimulationSystemGroup>();
            var recovery = world.GetOrCreateSystemManaged<UnitNavigationRecoverySystem>();
            var observer = world.CreateSystemManaged<PrototypeMovementObserver>();
            group.AddSystemToUpdateList(recovery);
            group.AddSystemToUpdateList(observer);
            group.SortSystems();
            Assert.That(recovery.FinalApproachEnabled, Is.False);

            var units = new Entity[blockers.Length + 1];
            var previous = new float2[units.Length];
            var current = new float2[units.Length];
            var liveBlockers = new float2[blockers.Length];
            units[0] = rig.Add(ReachabilityStart);
            previous[0] = ReachabilityStart;
            for (int i = 0; i < blockers.Length; i++)
            {
                units[i + 1] = rig.Add(blockers[i]);
                previous[i + 1] = blockers[i];
            }
            observer.Units = units;
            observer.Positions = new float2[units.Length];
            SelectAndCommand(rig, units, 0, 1, ReachabilityGoal);
            TestContext.Out.WriteLine($"INPUT {scenario} run={run} AStar Flow=false FinalHandoff=false grid=24x24 cell=1 dt=0.05 steps=400 command=0");
            for (int i = 0; i < units.Length; i++)
                TestContext.Out.WriteLine(FormattableString.Invariant($"START unit={i + 1} pos={previous[i]}"));

            var summary = new CongestionSample();
            float minimumApplied = float.PositiveInfinity;
            float minimumOverlap = float.PositiveInfinity;
            float blockerDrift = 0;
            float overlapAdjustment = 0;
            float nearestGoal = math.distance(ReachabilityStart, ReachabilityGoal);
            uint lastProbe = 0;
            int launchStep = -1, arrivedStep = -1, waitingSteps = 0, recoverySteps = 0;
            int clearButIdle = 0, probeExits = 0, repeatedProbeExits = 0, invalidCells = 0;
            float2 lastExit = default;
            for (int step = 0; step < CongestionSteps; step++)
            {
                rig.Step();
                for (int i = 0; i < units.Length; i++)
                {
                    current[i] = rig.Position(units[i]);
                    if (!rig.Grid.TryWorldToCell(current[i], out var cell) || !rig.Grid.AsReadOnly().IsWalkable(cell) ||
                        !rig.Grid.TryWorldToCell(observer.Positions[i], out var appliedCell) ||
                        !rig.Grid.AsReadOnly().IsWalkable(appliedCell))
                        invalidCells++;
                    for (int j = 0; j < i; j++)
                    {
                        minimumApplied = math.min(minimumApplied, math.distance(observer.Positions[i], observer.Positions[j]));
                        minimumOverlap = math.min(minimumOverlap, math.distance(current[i], current[j]));
                    }
                    if (i == 0) continue;
                    liveBlockers[i - 1] = previous[i];
                    blockerDrift = math.max(blockerDrift, math.distance(current[i], blockers[i - 1]));
                }

                Entity mover = units[0];
                var nav = rig.State(mover);
                var progress = rig.Manager.GetComponentData<UnitMovementProgress>(mover);
                var arrival = rig.Manager.GetComponentData<UnitArrivalState>(mover);
                var avoidance = rig.Manager.GetComponentData<UnitAvoidanceVelocity>(mover);
                float2 applied = observer.Positions[0] - previous[0];
                float2 net = current[0] - previous[0];
                overlapAdjustment += math.distance(observer.Positions[0], current[0]);
                float distance = math.distance(current[0], ReachabilityGoal);
                nearestGoal = math.min(nearestGoal, distance);
                summary.Record(step, nav, arrival, progress, distance, math.length(applied), math.length(net));
                if (nav.CanMove && launchStep < 0) launchStep = step;
                if (nav.Status == NavigationMoveStatus.Arrived && arrivedStep < 0) arrivedStep = step;
                if (progress.State == UnitMovementState.Waiting && arrivedStep < 0) waitingSteps++;
                if (nav.Recovery.OwnsSteering) recoverySteps++;

                // Reconstruct a direct navigation request, separately from avoidance and retry outputs.
                float2 target = nav.Recovery.OwnsSteering ? nav.Recovery.Target : nav.Steering;
                float2 offset = target - previous[0];
                float2 direct = math.normalizesafe(offset) * math.min(math.length(offset), 5 * CongestionDelta);
                bool geometry = nav.CanMove && nav.MovementConstraint.Allows(previous[0], previous[0] + direct);
                float clearance = MinimumClearance(previous[0], previous[0] + direct, liveBlockers, out int primary);
                if (geometry && clearance >= diameter && math.lengthsq(direct) > .000001f && math.lengthsq(net) < .000001f)
                    clearButIdle++;

                bool probed = progress.ProbeCount != lastProbe;
                if (probed && progress.State == UnitMovementState.Retrying && math.any(progress.RetryStep != float2.zero))
                {
                    if (probeExits > 0 && math.distance(lastExit, progress.RetryStep) < .001f) repeatedProbeExits++;
                    lastExit = progress.RetryStep;
                    probeExits++;
                }
                lastProbe = progress.ProbeCount;
                if (probed || step == launchStep || step == arrivedStep || step == CongestionSteps - 1)
                {
                    TestContext.Out.WriteLine(FormattableString.Invariant($"FRAME step={step} pos={previous[0]} goalDistance={distance:F6} nav={nav.Status} arrival={arrival.Status} progress={progress.State}/{progress.Reason} recovery={nav.Recovery.Phase}/{nav.Recovery.Outcome} cursor={nav.Cursor}/{nav.Count} ") +
                        FormattableString.Invariant($"direct={direct} geometryClear={geometry} directClearance={clearance:F6} directNearestUnit={primary + 2} avoidance={avoidance.Mode}/{avoidance.Velocity} retry={progress.RetryStep} applied={applied} postOverlap={current[0]} probeCount={lastProbe}"));
                }

                Array.Copy(current, previous, current.Length);
                if (rig.Navigation.PendingCount > 0)
                    Thread.Sleep(1);
            }

            var finalNav = rig.State(units[0]);
            var finalArrival = rig.Manager.GetComponentData<UnitArrivalState>(units[0]);
            bool safe = minimumApplied >= .69998f && minimumOverlap >= .69998f && invalidCells == 0 && blockerDrift < .00001f;
            TestContext.Out.WriteLine(FormattableString.Invariant($"RESULT {scenario} run={run} safe={safe} arrived={(arrivedStep >= 0 ? 1 : 0)}/1 step={arrivedStep} maxStall={summary.LongestStall * CongestionDelta:F2} minApplied={minimumApplied:F6} minOverlap={minimumOverlap:F6} ") +
                FormattableString.Invariant($"travel={summary.Net:F6} appliedTravel={summary.Movement:F6} bestDistance={nearestGoal:F6} finalDistance={math.distance(current[0], ReachabilityGoal):F6} overlapAdjustment={overlapAdjustment:F6} blockerDrift={blockerDrift:F6} invalidCells={invalidCells} ") +
                FormattableString.Invariant($"nav={finalNav.Status} arrival={finalArrival.Status} recovery={finalNav.Recovery.Phase}/{finalNav.Recovery.Outcome} waitingSteps={waitingSteps} recoverySteps={recoverySteps} probes={lastProbe} retryExits={probeExits} repeatedExits={repeatedProbeExits} clearDirectButIdle={clearButIdle}"));
            return safe;
        }

        private static float MinimumClearance(float2 from, float2 to, float2[] blockers, out int nearest)
        {
            float2 segment = to - from;
            float lengthSquared = math.lengthsq(segment);
            float clearance = float.PositiveInfinity;
            nearest = -1;
            for (int i = 0; i < blockers.Length; i++)
            {
                float t = lengthSquared > 0 ? math.saturate(math.dot(blockers[i] - from, segment) / lengthSquared) : 0;
                float distance = math.distance(blockers[i], from + t * segment);
                if (distance >= clearance) continue;
                nearest = i;
                clearance = distance;
            }
            return clearance;
        }
    }
}
#endif
