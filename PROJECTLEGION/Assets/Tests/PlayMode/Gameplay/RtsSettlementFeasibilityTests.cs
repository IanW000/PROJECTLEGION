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
    internal partial class SettlementTestMovementGate : SystemBase
    {
        internal Entity Candidate;
        internal bool Hold;
        internal bool Masked;

        protected override void OnUpdate()
        {
            if (!Hold || !EntityManager.Exists(Candidate) ||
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
        private const int SettlementSubject = 4;

        [Test]
        public void SettlementClosureTimeline()
        {
            for (int run = 1; run <= 3; run++)
                TraceSettlement(run);
        }

        private static void TraceSettlement(int run)
        {
            using var direct = new Simulation(OpenGrid(48, 36, (_, _) => true), false);
            using var rig = new Simulation(OpenGrid(48, 36, (x, z) => z != 16 || x < 16 || x > 30),
                true, sortSystems: true);
            var units = new Entity[10];
            var position = new float2[10];
            var order = new int[9];
            var angles = new float[10];
            ConfigureFullRoutePipeline(rig, units);
            for (int i = 0; i < units.Length; i++)
            {
                float2 initial = new float2(13.5f + i * 1.1f, 26.5f);
                units[i] = rig.Add(initial);
                direct.Add(initial);
            }
            for (int step = 0; step < 4; step++)
            {
                rig.Step();
                direct.Step();
            }
            rig.Command(new float2(26.5f, 7.5f));
            direct.Command(new float2(26.5f, 7.5f));

            int first = -1, lastOpened = -1, transitions = 0;
            bool wasClosed = false;
            float radius = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            for (int step = 0; step < 1480; step++)
            {
                rig.Step();
                if (step < 80) direct.Step();
                for (int i = 0; i < units.Length; i++)
                    position[i] = rig.Position(units[i]);
                var state = rig.Manager.GetComponentData<UnitArrivalState>(units[SettlementSubject]);
                float2 goal = state.OriginalSlot;
                int ring = state.HasCommand ? FindExclusionRing(position, goal, radius, order, angles) : 0;
                bool closed = ring != 0;
                if (closed && first == -1) first = step;
                if (!closed && wasClosed) lastOpened = step;
                if (closed != wasClosed)
                {
                    transitions++;
                    TestContext.Out.WriteLine($"EDGE run={run} step={step} closed={closed} mask={ring} goal={goal} subject={position[SettlementSubject]}");
                }
                if (step >= 150 && step <= 430 || closed != wasClosed || step == 1479)
                {
                    var row = new System.Text.StringBuilder($"POSE {run} {step} {ring}");
                    for (int i = 0; i < units.Length; i++)
                    {
                        var nav = rig.State(units[i]);
                        row.Append(FormattableString.Invariant($" {position[i].x:R},{position[i].y:R},{nav.Status}"));
                    }
                    TestContext.Out.WriteLine(row.ToString());
                }
                wasClosed = closed;
                if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
            }
            TestContext.Out.WriteLine($"RESULT run={run} firstClosed={first} lastUncertified={lastOpened} transitions={transitions} arrived={rig.Navigation.Arrived}");
        }

        [Test]
        public void SettlementHoldCounterfactual()
        {
            for (int run = 1; run <= 3; run++)
                RunSettlementHold(run);
        }

        private static void RunSettlementHold(int run)
        {
            const int candidate = 5;
            const int holdBudget = 240;
            float2 certifiedPose = new float2(27.459078f, 8.720061f);
            using var direct = new Simulation(OpenGrid(48, 36, (_, _) => true), false);
            using var rig = new Simulation(OpenGrid(48, 36, (x, z) => z != 16 || x < 16 || x > 30),
                true, sortSystems: true);
            var units = new Entity[10];
            var recovery = ConfigureFullRoutePipeline(rig, units);
            var group = rig.TestWorld.GetExistingSystemManaged<SimulationSystemGroup>();
            var observer = rig.TestWorld.GetExistingSystemManaged<PrototypeMovementObserver>();
            var gate = rig.TestWorld.CreateSystemManaged<SettlementTestMovementGate>();
            group.AddSystemToUpdateList(gate);
            group.SortSystems();
            using (var order = group.GetAllSystems())
            {
                int waiting = -1, mask = -1, movement = -1;
                for (int i = 0; i < order.Length; i++)
                {
                    var handle = order[i];
                    if (handle.Equals(rig.TestWorld.GetExistingSystemManaged<UnitWaitingProbeSystem>().SystemHandle)) waiting = i;
                    if (handle.Equals(gate.SystemHandle)) mask = i;
                    if (handle.Equals(rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>().SystemHandle)) movement = i;
                }
                Assert.That(waiting >= 0 && waiting < mask && mask < movement, Is.True);
            }
            for (int i = 0; i < units.Length; i++)
            {
                float2 initial = new float2(13.5f + i * 1.1f, 26.5f);
                units[i] = rig.Add(initial);
                direct.Add(initial);
            }
            gate.Candidate = units[candidate];
            for (int step = 0; step < 4; step++)
            {
                rig.Step();
                direct.Step();
            }
            rig.Command(new float2(26.5f, 7.5f));
            direct.Command(new float2(26.5f, 7.5f));

            var positions = new float2[10];
            var orderBuffer = new int[9];
            var angles = new float[10];
            int started = -1, released = -1, subjectArrived = -1, candidateArrived = -1, closedSteps = 0;
            int invalidCells = 0, maskedSteps = 0, witnessSteps = 0;
            float2 holdPose = default;
            float minApply = float.PositiveInfinity, minOverlap = float.PositiveInfinity, holdDrift = 0;
            float best = float.PositiveInfinity;
            float radius = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            UnitNavigationState identity = default;
            var witness = new[] { new float2(24.8f, 8.45f), new float2(25.3f, 8.95f),
                new float2(26.4f, 9.4f), new float2(27.6f, 9.45f), new float2(27.95f, 9.25f),
                new float2(28.85f, 8.35f) };
            var neighbors = new float2[9];
            for (int step = 0; step < 1480; step++)
            {
                var nav = rig.State(units[candidate]);
                if (started < 0 && step >= 300 && step <= 360 && nav.Status == NavigationMoveStatus.Following &&
                    !nav.Recovery.OwnsSteering && math.distance(rig.Position(units[candidate]), certifiedPose) < .002f)
                {
                    holdPose = rig.Position(units[candidate]);
                    identity = nav;
                    started = step;
                    gate.Hold = true;
                    TestContext.Out.WriteLine($"HOLD run={run} step={step} pose={holdPose} original={rig.Target(units[candidate])}");
                }
                if (gate.Hold && (subjectArrived >= 0 || step - started >= holdBudget ||
                    nav.Command != identity.Command || nav.Generation != identity.Generation || nav.Reset != identity.Reset ||
                    nav.TargetVersion != identity.TargetVersion || nav.ModeVersion != identity.ModeVersion))
                {
                    gate.Hold = false;
                    released = step;
                    TestContext.Out.WriteLine($"RELEASE run={run} step={step} subjectArrived={subjectArrived}");
                }

                rig.Step();
                if (gate.Masked) maskedSteps++;
                gate.Restore();
                if (step < 80) direct.Step();
                for (int i = 0; i < units.Length; i++)
                {
                    positions[i] = rig.Position(units[i]);
                    if (!rig.Grid.TryWorldToCell(positions[i], out var cell) ||
                        !rig.Grid.AsReadOnly().IsWalkable(cell) ||
                        !rig.Grid.TryWorldToCell(observer.Positions[i], out var applyCell) ||
                        !rig.Grid.AsReadOnly().IsWalkable(applyCell)) invalidCells++;
                    for (int j = 0; j < i; j++)
                    {
                        minApply = math.min(minApply, math.distance(observer.Positions[i], observer.Positions[j]));
                        minOverlap = math.min(minOverlap, math.distance(positions[i], positions[j]));
                    }
                }
                if (gate.Hold)
                {
                    holdDrift = math.max(holdDrift, math.distance(holdPose, positions[candidate]));
                    float2 goal = rig.Target(units[SettlementSubject]);
                    if (FindExclusionRing(positions, goal, radius, orderBuffer, angles) != 0) closedSteps++;
                    for (int i = 0, n = 0; i < positions.Length; i++)
                        if (i != SettlementSubject) neighbors[n++] = positions[i];
                    float clearance = MinimumClearance(positions[SettlementSubject], witness[0], neighbors, out _);
                    for (int i = 1; i < witness.Length; i++)
                        clearance = math.min(clearance, MinimumClearance(witness[i - 1], witness[i], neighbors, out _));
                    clearance = math.min(clearance, MinimumClearance(witness[witness.Length - 1], goal, neighbors, out _));
                    if (clearance >= radius) witnessSteps++;
                }
                var subject = rig.State(units[SettlementSubject]);
                if (started >= 0)
                    best = math.min(best, math.distance(positions[SettlementSubject], rig.Target(units[SettlementSubject])));
                if (subjectArrived < 0 && subject.Status == NavigationMoveStatus.Arrived) subjectArrived = step;
                if (candidateArrived < 0 && rig.State(units[candidate]).Status == NavigationMoveStatus.Arrived) candidateArrived = step;
                if (started >= 0 && (step == started || step == released || step % 30 == 0 || step == 1479))
                {
                    var arrival = rig.Manager.GetComponentData<UnitArrivalState>(units[SettlementSubject]);
                    var movement = rig.Manager.GetComponentData<UnitMovementProgress>(units[SettlementSubject]);
                    TestContext.Out.WriteLine($"TRIAL run={run} step={step} subjectPos={positions[SettlementSubject]} subject={subject.Status}/{arrival.Status}/{movement.State} candidatePos={positions[candidate]} candidate={rig.State(units[candidate]).Status} hold={gate.Hold}");
                }
                if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
            }
            TestContext.Out.WriteLine(FormattableString.Invariant($"COUNTERFACTUAL run={run} start={started} release={released} subjectArrived={subjectArrived} candidateArrived={candidateArrived} totalArrived={rig.Navigation.Arrived} minApply={minApply:F6} minOverlap={minOverlap:F6} invalidCells={invalidCells} holdDrift={holdDrift:F6} maskedSteps={maskedSteps} closedSteps={closedSteps} witnessSteps={witnessSteps} bestSubjectDistance={best:F6} searches={recovery.SearchesStarted}"));
            Assert.That(minApply, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(minOverlap, Is.GreaterThanOrEqualTo(.69998f));
            Assert.That(invalidCells, Is.Zero);
        }

        // A polygon edge shorter than twice the exclusion radius is wholly forbidden.
        // Angularly ordered subsets give simple candidate polygons; a miss is not a path proof.
        private static int FindExclusionRing(float2[] positions, float2 goal, float radius, int[] order, float[] angles)
        {
            int count = 0;
            for (int i = 0; i < positions.Length; i++)
            {
                if (i == SettlementSubject || math.distancesq(goal, positions[i]) > 9) continue;
                float2 offset = positions[i] - goal;
                angles[i] = math.atan2(offset.y, offset.x);
                int index = count++;
                while (index > 0 && angles[order[index - 1]] > angles[i])
                {
                    order[index] = order[index - 1];
                    index--;
                }
                order[index] = i;
            }

            float maximumEdgeSquared = math.square(2 * radius - .00001f);
            for (int subset = 7; subset < 1 << count; subset++)
            {
                if (math.countbits((uint)subset) < 3) continue;
                bool containsGoal = false, containsSubject = false;
                int first = -1, last = -1, members = 0;
                for (int i = 0; i < count; i++)
                {
                    if ((subset & (1 << i)) == 0) continue;
                    int unit = order[i];
                    if (last >= 0 && math.distancesq(positions[last], positions[unit]) >= maximumEdgeSquared)
                        break;
                    if (last >= 0)
                    {
                        containsGoal ^= RayCrosses(goal, positions[last], positions[unit]);
                        containsSubject ^= RayCrosses(positions[SettlementSubject], positions[last], positions[unit]);
                    }
                    if (first < 0) first = unit;
                    last = unit;
                    members |= 1 << unit;
                }
                if (math.countbits((uint)members) != math.countbits((uint)subset) ||
                    math.distancesq(positions[last], positions[first]) >= maximumEdgeSquared)
                    continue;
                containsGoal ^= RayCrosses(goal, positions[last], positions[first]);
                containsSubject ^= RayCrosses(positions[SettlementSubject], positions[last], positions[first]);
                if (containsGoal && !containsSubject) return members;
            }
            return 0;
        }

        private static bool RayCrosses(float2 point, float2 a, float2 b) =>
            (a.y > point.y) != (b.y > point.y) &&
            point.x < a.x + (b.x - a.x) * (point.y - a.y) / (b.y - a.y);
    }
}
#endif
