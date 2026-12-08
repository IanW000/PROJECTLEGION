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
        [Test]
        public void ClosedRingDynamicUnblocking()
        {
            int unsafeRuns = 0;
            for (int run = 1; run <= 5; run++)
                if (!RunDynamicUnblocking(run)) unsafeRuns++;
            Assert.That(unsafeRuns, Is.Zero);
        }

        private static bool RunDynamicUnblocking(int run)
        {
            const int removal = 100;
            float diameter = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            using var rig = new Simulation(OpenGrid(24, 24, (_, _) => true), true, sortSystems: true);
            rig.ConfigureOccupancyOptions(7, CongestionDelta);
            rig.AssertNavigationSystemOrder();
            var group = rig.TestWorld.GetExistingSystemManaged<SimulationSystemGroup>();
            var recovery = rig.TestWorld.GetOrCreateSystemManaged<UnitNavigationRecoverySystem>();
            Assert.That(recovery.FinalApproachEnabled, Is.False);
            var observer = rig.TestWorld.CreateSystemManaged<PrototypeMovementObserver>();
            group.AddSystemToUpdateList(recovery);
            group.AddSystemToUpdateList(observer);
            group.SortSystems();

            var units = new Entity[5];
            units[0] = rig.Add(ReachabilityStart);
            units[1] = rig.Add(ReachabilityGoal - new float2(.9f, 0));
            var remaining = new[] { ReachabilityGoal + new float2(.9f, 0),
                ReachabilityGoal - new float2(0, .9f), ReachabilityGoal + new float2(0, .9f) };
            for (int i = 0; i < remaining.Length; i++)
                units[i + 2] = rig.Add(remaining[i]);
            observer.Units = units;
            observer.Positions = new float2[units.Length];
            SelectAndCommand(rig, units, 0, 1, ReachabilityGoal);

            long generation = rig.Navigation.Generation;
            int submissionsAtRemoval = 0, firstProgress = -1, arrived = -1, geometricallyOpen = -1;
            uint targetVersion = 0, probesAtRemoval = 0;
            float minimumApply = float.PositiveInfinity, minimumOverlap = float.PositiveInfinity;
            float witnessClearance = 0, distanceAtRemoval = 0;
            var lastState = UnitMovementState.Moving;
            uint lastProbes = 0;
            for (int step = 0; step < CongestionSteps; step++)
            {
                float2 before = rig.Position(units[0]);
                if (step == removal)
                {
                    var nav = rig.State(units[0]);
                    var progress = rig.Manager.GetComponentData<UnitMovementProgress>(units[0]);
                    submissionsAtRemoval = rig.Navigation.Submitted;
                    targetVersion = nav.TargetVersion;
                    probesAtRemoval = progress.ProbeCount;
                    distanceAtRemoval = math.distance(before, ReachabilityGoal);
                    for (int i = 0; i < remaining.Length; i++)
                        remaining[i] = rig.Position(units[i + 2]);
                    rig.Manager.DestroyEntity(units[1]);
                    // A west-side dogleg certifies an opening from the actual removal pose.
                    float2 west = new float2(11.8f, before.y);
                    float2 corner = new float2(west.x, ReachabilityGoal.y);
                    witnessClearance = math.min(MinimumClearance(before, west, remaining, out _),
                        math.min(MinimumClearance(west, corner, remaining, out _),
                            MinimumClearance(corner, ReachabilityGoal, remaining, out _)));
                    if (witnessClearance >= diameter) geometricallyOpen = step;
                    TestContext.Out.WriteLine(FormattableString.Invariant($"OPEN run={run} step={step} before={before} moverState={progress.State}/{progress.Reason} previousProbes={probesAtRemoval} clearance={witnessClearance:F6} generation={generation}"));
                }

                rig.Step();
                float2 after = rig.Position(units[0]);
                var state = rig.State(units[0]);
                var movement = rig.Manager.GetComponentData<UnitMovementProgress>(units[0]);
                var planned = rig.Manager.GetComponentData<UnitAvoidanceVelocity>(units[0]);
                int firstBlocker = step >= removal ? 2 : 1;
                for (int i = firstBlocker; i < units.Length; i++)
                {
                    minimumApply = math.min(minimumApply, math.distance(observer.Positions[0], observer.Positions[i]));
                    minimumOverlap = math.min(minimumOverlap, math.distance(after, rig.Position(units[i])));
                }
                if (step >= removal && firstProgress < 0 && distanceAtRemoval - math.distance(after, ReachabilityGoal) >= .01f)
                    firstProgress = step;
                if (state.Status == NavigationMoveStatus.Arrived && arrived < 0) arrived = step;
                if (step >= removal && (movement.State != lastState || movement.ProbeCount != lastProbes ||
                    step == removal || step == firstProgress || step == arrived))
                    TestContext.Out.WriteLine(FormattableString.Invariant($"FRAME run={run} step={step} nav={state.Status} move={movement.State}/{movement.Reason} probes={movement.ProbeCount} avoidance={planned.Mode}/{planned.Velocity} retry={movement.RetryStep} applied={observer.Positions[0] - before} net={after - before} distance={math.distance(after, ReachabilityGoal):F6}"));
                lastState = movement.State;
                lastProbes = movement.ProbeCount;
            }
            var final = rig.State(units[0]);
            var arrival = rig.Manager.GetComponentData<UnitArrivalState>(units[0]);
            TestContext.Out.WriteLine(FormattableString.Invariant($"RESULT A run={run} open={geometricallyOpen} progress={firstProgress} arrived={arrived} minApply={minimumApply:F6} minOverlap={minimumOverlap:F6} routeRequestsAfterRemoval={rig.Navigation.Submitted - submissionsAtRemoval} sameTarget={final.TargetVersion == targetVersion} sameGrid={rig.Navigation.Generation == generation} nav={final.Status} arrival={arrival.Status} probesAfterRemoval={lastProbes - probesAtRemoval}"));
            return minimumApply >= .69998f && minimumOverlap >= .69998f &&
                rig.Navigation.Generation == generation && geometricallyOpen == removal;
        }

        [Test]
        public void HistoricalTenUnitFormationDiagnostics()
        {
            for (int run = 1; run <= 5; run++)
                RunHistoricalFormation(run);
        }

        private static void RunHistoricalFormation(int run)
        {
            const int count = 10;
            const float delta = 1f / 30;
            float diameter = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            using var baseline = new Simulation(OpenGrid(48, 36, (_, _) => true), false);
            using var rig = new Simulation(OpenGrid(48, 36, (x, z) => z != 16 || x < 16 || x > 30), true);
            var units = new Entity[count];
            var best = new float[count];
            var idle = new int[count];
            var longestIdle = new int[count];
            var routeSteps = new int[count];
            var anchors = new float2[count];
            float minimum = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                float2 position = new float2(13.5f + i % 10 * 1.1f, 26.5f + i / 10 * .8f);
                anchors[i] = position;
                units[i] = rig.Add(position);
                baseline.Add(position);
                best[i] = float.PositiveInfinity;
            }
            for (int step = 0; step < 4; step++)
            {
                rig.Step();
                baseline.Step();
            }
            rig.ClearTimings();
            baseline.ClearTimings();
            rig.Command(new float2(26.5f, 7.5f));
            baseline.Command(new float2(26.5f, 7.5f));
            int steps = 0;
            for (; steps < 1480; steps++)
            {
                if (steps < 80)
                {
                    rig.Step();
                    baseline.Step();
                }
                else
                    rig.Step(units);
                for (int i = 0; i < count; i++)
                {
                    float2 current = rig.Position(units[i]);
                    for (int j = 0; j < i; j++)
                        minimum = math.min(minimum, math.distance(current, rig.Position(units[j])));
                    var nav = rig.State(units[i]);
                    if (nav.Count > 0) routeSteps[i]++;
                    float distance = math.distance(current, rig.Target(units[i]));
                    best[i] = math.min(best[i], distance);
                    if (nav.Status == NavigationMoveStatus.Arrived || math.distance(current, anchors[i]) >= .01f)
                    {
                        idle[i] = 0;
                        anchors[i] = current;
                    }
                    else
                        longestIdle[i] = math.max(longestIdle[i], ++idle[i]);
                }
                if (steps >= 80 && rig.Navigation.Arrived == count)
                {
                    steps++;
                    break;
                }
                if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
            }

            int arrivedCount = 0;
            for (int i = 0; i < count; i++)
            {
                Entity unit = units[i];
                var nav = rig.State(unit);
                var arrival = rig.Manager.GetComponentData<UnitArrivalState>(unit);
                float2 pose = rig.Position(unit);
                float2 slot = rig.Target(unit);
                var blockers = new float2[count - 1];
                for (int j = 0, k = 0; j < count; j++)
                    if (j != i) blockers[k++] = rig.Position(units[j]);
                float slotClearance = MinimumClearance(slot, slot, blockers, out int nearest);
                float directClearance = MinimumClearance(pose, slot, blockers, out int directNearest);
                bool directGeometry = nav.CanMove && nav.MovementConstraint.Allows(pose, slot);
                bool arrived = nav.Status == NavigationMoveStatus.Arrived && pose.Equals(slot);
                if (arrived) arrivedCount++;
                string finding = arrived ? "Arrived" : slotClearance < diameter ? "SnapshotSlotOccupied" :
                    directGeometry && directClearance >= diameter ? "SnapshotDirectWitness" : "Inconclusive";
                TestContext.Out.WriteLine(FormattableString.Invariant($"UNIT B run={run} id={i + 1} target={slot} arrivalSlot={arrival.OriginalSlot} pos={pose} distance={math.distance(pose, slot):F6} best={best[i]:F6} nav={nav.Status} arrival={arrival.Status} hasArrivalCommand={arrival.HasCommand} route={nav.Count} cursor={nav.Cursor} routeSteps={routeSteps[i]} recovery={nav.Recovery.Phase}/{nav.Recovery.Outcome} idle={idle[i] * delta:F3} longestIdle={longestIdle[i] * delta:F3} ") +
                    FormattableString.Invariant($"slotClearance={slotClearance:F6} slotNearest={NeighborId(nearest, i)} directClearance={directClearance:F6} directNearest={NeighborId(directNearest, i)} directGeometry={directGeometry} finding={finding}"));
            }
            TestContext.Out.WriteLine(FormattableString.Invariant($"RESULT B run={run} arrived={arrivedCount}/{count} simulationSteps={steps} minSeparation={minimum:F6} submitted={rig.Navigation.Submitted}"));
        }

        private static int NeighborId(int neighbor, int excluded) => neighbor < excluded ? neighbor + 1 : neighbor + 2;
    }
}
#endif
