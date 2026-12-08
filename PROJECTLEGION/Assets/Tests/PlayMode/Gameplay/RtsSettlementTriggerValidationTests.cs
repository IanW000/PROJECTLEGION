#if UNITY_EDITOR
using System;
using System.Threading;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay.Tests
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(UnitWaitingProbeSystem))]
    [UpdateBefore(typeof(UnitMovementSystem))]
    internal partial class SettlementGuardedTestGate : SystemBase
    {
        internal Entity Candidate;
        internal bool Hold, Masked;

        protected override void OnUpdate()
        {
            if (!Hold || !EntityManager.Exists(Candidate)) return;
            EntityManager.CompleteDependencyBeforeRO<UnitNavigationState>();
            if (EntityManager.GetComponentData<UnitNavigationState>(Candidate).Recovery.OwnsSteering ||
                !EntityManager.IsComponentEnabled<UnitMoveTarget>(Candidate))
                return;
            EntityManager.SetComponentEnabled<UnitMoveTarget>(Candidate, false);
            Masked = true;
        }

        internal void Restore()
        {
            if (!Masked) return;
            EntityManager.CompleteDependencyBeforeRW<UnitMoveTarget>();
            if (EntityManager.Exists(Candidate)) EntityManager.SetComponentEnabled<UnitMoveTarget>(Candidate, true);
            Masked = false;
        }
    }

    public sealed partial class RtsUnitNavigationTests
    {
        private const int HoldCandidate = 5;
        private const int HoldDurationLimit = 240;
        private static readonly float2 OldTriggerPoint = new float2(27.459078f, 8.720061f);

        [Test]
        public void DiagnoseSettlementTrigger()
        {
            for (int run = 1; run <= 3; run++)
                ObserveSettlementTrigger(run, false);
        }

        [Test]
        public void ControlledPhysicalSettlementHold()
        {
            for (int run = 1; run <= 3; run++)
                ObserveSettlementTrigger(run, true);
        }

        private static void ObserveSettlementTrigger(int run, bool intervene)
        {
            using var direct = new Simulation(OpenGrid(48, 36, (_, _) => true), false);
            using var rig = new Simulation(OpenGrid(48, 36, (x, z) => z != 16 || x < 16 || x > 30),
                true, sortSystems: true);
            var units = new Entity[10];
            var recovery = ConfigureFullRoutePipeline(rig, units);
            var observer = rig.TestWorld.GetExistingSystemManaged<PrototypeMovementObserver>();
            var group = rig.TestWorld.GetExistingSystemManaged<SimulationSystemGroup>();
            var gate = rig.TestWorld.CreateSystemManaged<SettlementGuardedTestGate>();
            group.AddSystemToUpdateList(gate);
            group.SortSystems();
            using (var order = group.GetAllSystems())
            {
                var spine = new[] { rig.TestWorld.GetExistingSystemManaged<UnitWaitingProbeSystem>().SystemHandle,
                    gate.SystemHandle, rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>().SystemHandle,
                    observer.SystemHandle, rig.TestWorld.GetExistingSystemManaged<UnitOverlapResolutionSystem>().SystemHandle };
                int index = 0;
                foreach (var handle in order)
                    if (index < spine.Length && handle.Equals(spine[index])) index++;
                Assert.That(index, Is.EqualTo(spine.Length));
            }

            var poses = new float2[10];
            var preceding = new float2[10];
            for (int i = 0; i < units.Length; i++)
            {
                poses[i] = new float2(13.5f + i * 1.1f, 26.5f);
                units[i] = rig.Add(poses[i]);
                direct.Add(poses[i]);
            }
            gate.Candidate = units[HoldCandidate];
            for (int step = 0; step < 4; step++)
            {
                rig.Step();
                direct.Step();
            }
            rig.Command(new float2(26.5f, 7.5f));
            direct.Command(new float2(26.5f, 7.5f));

            var orderBuffer = new int[9];
            var angles = new float[10];
            var masks = new int[8];
            var blockers = new float2[9];
            var witness = new[] { new float2(24.8f, 8.45f), new float2(25.3f, 8.95f),
                new float2(26.4f, 9.4f), new float2(27.6f, 9.45f), new float2(27.95f, 9.25f),
                new float2(28.85f, 8.35f) };
            var earlyWitness = new[] { new float2(24.35f, 6.95f), new float2(26.1f, 5.2f) };
            var heldWitness = new[] { new float2(24.45f, 9.25f), new float2(25.75f, 10.5f),
                new float2(26.1f, 10.55f), new float2(26.4f, 10.5f), new float2(27.65f, 9.3f) };
            float diameter = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            float minimumApply = float.PositiveInfinity, minimumNet = float.PositiveInfinity;
            float closestOld = float.PositiveInfinity, maximumApplyDrift = 0, maximumNetDrift = 0;
            float distanceAtHold = 0;
            int start = -1, end = -1, progressStep = -1, subjectArrived = -1, candidateArrived = -1, unitEightArrived = -1;
            int maskSteps = 0, closedSteps = 0, witnessSteps = 0, nearOrphanSteps = 0;
            string release = "none";
            bool originalRouteAtRelease = false, targetAtRelease = false, unitEightDetour = false;
            float2 heldPose = default, heldTarget = default, releasePose = default;
            UnitNavigationState held = default;
            for (int step = 0; step < 1480; step++)
            {
                var candidate = rig.State(units[HoldCandidate]);
                var subject = rig.State(units[SettlementSubject]);
                float2 goal = rig.Target(units[SettlementSubject]);
                float distance = math.distance(poses[HoldCandidate], OldTriggerPoint);
                if (step >= 300 && step <= 360 && !intervene)
                {
                    int mask = (candidate.Status == NavigationMoveStatus.Following ? 1 : 0) |
                        (!candidate.Recovery.OwnsSteering ? 2 : 0) | (distance < .002f ? 4 : 0);
                    masks[mask]++;
                    var move = rig.Manager.GetComponentData<UnitMovementProgress>(units[HoldCandidate]);
                    TestContext.Out.WriteLine(FormattableString.Invariant($"DIAG run={run} step={step} mask={mask} distance={distance:F7} pos={poses[HoldCandidate]} nav={candidate.Status} movement={move.State}/{move.Reason} f2={candidate.Recovery.OwnsSteering}/{candidate.Recovery.Phase}/segment{candidate.Recovery.Segment}"));
                    closestOld = math.min(closestOld, distance);
                }

                if (intervene && start < 0 && step >= 198 && step <= 199 &&
                    subject.Command != 0 && subject.Command == candidate.Command && subject.CanMove &&
                    candidate.CanMove && !candidate.Recovery.OwnsSteering)
                {
                    int ring = FindExclusionRing(poses, goal, diameter, orderBuffer, angles);
                    // Estimate one next movement using measured displacement. This is a diagnostic
                    // risk signal, not the actual next candidate chosen inside Movement Apply.
                    float2 saved = poses[HoldCandidate];
                    float2 observed = saved - preceding[HoldCandidate];
                    poses[HoldCandidate] += observed;
                    int predicted = FindExclusionRing(poses, goal, diameter, orderBuffer, angles);
                    poses[HoldCandidate] = saved;
                    float clearance = math.max(SettlementWitnessClearance(poses, goal, witness, blockers),
                        math.max(SettlementWitnessClearance(poses, goal, earlyWitness, blockers),
                            SettlementWitnessClearance(poses, goal, heldWitness, blockers)));
                    bool predictedClosure = predicted != 0 && (predicted & (1 << HoldCandidate)) != 0;
                    // The bounded pre-closure timing window uses an independently checked
                    // witness. It tests physical hold only and does not establish prediction.
                    if (ring == 0 && clearance >= diameter)
                    {
                        start = step;
                        held = candidate;
                        heldTarget = rig.Target(units[HoldCandidate]);
                        heldPose = saved;
                        distanceAtHold = math.distance(poses[SettlementSubject], goal);
                        gate.Hold = true;
                        TestContext.Out.WriteLine(FormattableString.Invariant($"TRIGGER run={run} step={step} predicted={predictedClosure} pose={heldPose} witness={clearance:F7} subjectDistance={distanceAtHold:F7} route={held.Cursor}/{held.Count} f2={held.Recovery.OwnsSteering}"));
                    }
                }

                if (gate.Hold)
                {
                    bool obsolete = candidate.Command != held.Command || candidate.TargetVersion != held.TargetVersion ||
                        candidate.Generation != held.Generation || candidate.Reset != held.Reset || candidate.ModeVersion != held.ModeVersion;
                    if (subjectArrived >= 0 || step - start >= HoldDurationLimit || obsolete || candidate.Recovery.OwnsSteering)
                    {
                        end = step;
                        release = obsolete ? "identityChanged" : candidate.Recovery.OwnsSteering ? "f2Ownership" :
                            subjectArrived >= 0 ? "subjectArrived" : "timeout";
                        releasePose = poses[HoldCandidate];
                        originalRouteAtRelease = candidate.SlotVersion == held.SlotVersion &&
                            rig.Navigation.TryGetRouteCell(candidate, candidate.Cursor, out _);
                        targetAtRelease = rig.Target(units[HoldCandidate]).Equals(heldTarget);
                        gate.Hold = false;
                    }
                }

                Array.Copy(poses, preceding, poses.Length);
                rig.Step();
                bool masked = gate.Masked;
                gate.Restore();
                if (gate.Hold && !masked)
                {
                    gate.Hold = false;
                    end = step;
                    release = "gateOwnershipChanged";
                    releasePose = rig.Position(units[HoldCandidate]);
                }
                if (step < 80) direct.Step();
                for (int i = 0; i < units.Length; i++)
                {
                    poses[i] = rig.Position(units[i]);
                    Assert.That(rig.Grid.TryWorldToCell(poses[i], out var cell) &&
                        rig.Grid.AsReadOnly().IsWalkable(cell), Is.True);
                    Assert.That(rig.Grid.TryWorldToCell(observer.Positions[i], out var applyCell) &&
                        rig.Grid.AsReadOnly().IsWalkable(applyCell), Is.True);
                    Assert.That(CrossesFixtureWall(preceding[i], observer.Positions[i]) ||
                        CrossesFixtureWall(observer.Positions[i], poses[i]), Is.False,
                        "The continuous movement or overlap segment enters the blocked wall.");
                    for (int j = 0; j < i; j++)
                    {
                        minimumApply = math.min(minimumApply, math.distance(observer.Positions[i], observer.Positions[j]));
                        minimumNet = math.min(minimumNet, math.distance(poses[i], poses[j]));
                    }
                }
                Assert.That(minimumApply, Is.GreaterThanOrEqualTo(.69998f));
                Assert.That(minimumNet, Is.GreaterThanOrEqualTo(.69998f));
                if (gate.Hold)
                {
                    if (masked) maskSteps++;
                    maximumApplyDrift = math.max(maximumApplyDrift, math.distance(observer.Positions[HoldCandidate], preceding[HoldCandidate]));
                    maximumNetDrift = math.max(maximumNetDrift, math.distance(poses[HoldCandidate], heldPose));
                    if (!masked || maximumApplyDrift > .00001f || maximumNetDrift > .00001f) nearOrphanSteps++;
                    Assert.That(nearOrphanSteps, Is.Zero, "A hold must physically stop Movement Apply and post-Overlap motion.");
                    bool closed = FindExclusionRing(poses, goal, diameter, orderBuffer, angles) != 0;
                    float clearance = math.max(SettlementWitnessClearance(poses, goal, witness, blockers),
                        math.max(SettlementWitnessClearance(poses, goal, earlyWitness, blockers),
                            SettlementWitnessClearance(poses, goal, heldWitness, blockers)));
                    if (closed) closedSteps++;
                    if (clearance >= diameter) witnessSteps++;
                    float remaining = math.distance(poses[SettlementSubject], goal);
                    if (progressStep < 0 && distanceAtHold - remaining >= .01f) progressStep = step;
                    var after = rig.State(units[SettlementSubject]);
                    var progress = rig.Manager.GetComponentData<UnitMovementProgress>(units[SettlementSubject]);
                    TestContext.Out.WriteLine(FormattableString.Invariant($"HOLDSTEP run={run} step={step} closed={closed} witness={clearance:F7} subjectDistance={remaining:F7} unit5={after.Status}/{progress.State}/{after.Recovery.Phase} candidatePos={poses[HoldCandidate]}"));
                }

                if (subjectArrived < 0 && rig.State(units[SettlementSubject]).Status == NavigationMoveStatus.Arrived &&
                    poses[SettlementSubject].Equals(rig.Target(units[SettlementSubject]))) subjectArrived = step;
                if (candidateArrived < 0 && rig.State(units[HoldCandidate]).Status == NavigationMoveStatus.Arrived &&
                    poses[HoldCandidate].Equals(rig.Target(units[HoldCandidate]))) candidateArrived = step;
                var eight = rig.State(units[7]);
                if (eight.Recovery.Phase == NavigationRecoveryPhase.Detour) unitEightDetour = true;
                if (unitEightArrived < 0 && eight.Status == NavigationMoveStatus.Arrived &&
                    poses[7].Equals(rig.Target(units[7]))) unitEightArrived = step;
                if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
            }
            if (!intervene)
            {
                TestContext.Out.WriteLine(FormattableString.Invariant($"DIAG_RESULT run={run} masks={string.Join(",", masks)} closest={closestOld:F7} arrived={rig.Navigation.Arrived}"));
                return;
            }

            TestContext.Out.WriteLine(FormattableString.Invariant($"HOLD_RESULT run={run} start={start} end={end} reason={release} maskSteps={maskSteps} holdPos={heldPose} releasePos={releasePose} maxApplyDrift={maximumApplyDrift:F7} maxNetDrift={maximumNetDrift:F7} closedSteps={closedSteps} witnessSteps={witnessSteps} ") +
                FormattableString.Invariant($"unit5Progress={progressStep} unit5Arrived={subjectArrived} unit6Arrived={candidateArrived} unit8Detour={unitEightDetour} unit8Arrived={unitEightArrived} originalRouteAtRelease={originalRouteAtRelease} targetAtRelease={targetAtRelease} arrived={rig.Navigation.Arrived} minApply={minimumApply:F6} minNet={minimumNet:F6} searches={recovery.SearchesStarted}"));
        }

        private static bool CrossesFixtureWall(float2 start, float2 end)
        {
            // Exclude cell boundaries from the wall interior.
            float2 wallMin = new float2(16.00001f, 16.00001f);
            float2 wallMax = new float2(30.99999f, 16.99999f);
            float2 delta = end - start;
            float entry = 0, exit = 1;
            for (int axis = 0; axis < 2; axis++)
            {
                if (math.abs(delta[axis]) < .0000001f)
                {
                    if (start[axis] < wallMin[axis] || start[axis] > wallMax[axis]) return false;
                    continue;
                }
                float near = (wallMin[axis] - start[axis]) / delta[axis];
                float far = (wallMax[axis] - start[axis]) / delta[axis];
                entry = math.max(entry, math.min(near, far));
                exit = math.min(exit, math.max(near, far));
                if (entry > exit) return false;
            }
            return true;
        }

        private static float SettlementWitnessClearance(float2[] poses, float2 goal, float2[] witness, float2[] blockers)
        {
            for (int i = 0, n = 0; i < poses.Length; i++)
                if (i != SettlementSubject) blockers[n++] = poses[i];
            float clearance = MinimumClearance(poses[SettlementSubject], witness[0], blockers, out _);
            for (int i = 1; i < witness.Length; i++)
                clearance = math.min(clearance, MinimumClearance(witness[i - 1], witness[i], blockers, out _));
            return math.min(clearance, MinimumClearance(witness[witness.Length - 1], goal, blockers, out _));
        }
    }
}
#endif
