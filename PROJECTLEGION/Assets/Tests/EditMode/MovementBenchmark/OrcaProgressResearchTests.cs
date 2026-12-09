using System;
using System.Collections.Generic;
using NUnit.Framework;
using ProjectLegion.Benchmarks.Orca;
using Unity.Collections;
using Unity.Mathematics;

namespace ProjectLegion.MovementBenchmark.Tests
{
    public sealed partial class OrcaSolverTests
    {
        private const int ResearchSteps = 180;
        private const float PassageDistance = 2.5f;

        [TestCase("symmetric", 2f)]
        [TestCase("offset+", 2f)]
        [TestCase("offset-", 2f)]
        [TestCase("radius", 2f)]
        [TestCase("max-speed", 2f)]
        [TestCase("preferred-speed", 2f)]
        [TestCase("swapped", 2f)]
        [TestCase("reversed", 2f)]
        [TestCase("symmetric", .5f)]
        [TestCase("symmetric", 4f)]
        [TestCase("locked", 2f)]
        [TestCase("locked-left", 2f)]
        [TestCase("locked-right", 2f)]
        [TestCase("gap", 2f)]
        [TestCase("blocked", 2f)]
        [Category("OrcaKnownLimitations")]
        public void ProgressSensitivity(string layout, float horizon)
        {
            var agents = ResearchLayout(layout);
            var result = RunProgress(layout, agents, horizon, trace: layout is "symmetric" or "locked" && horizon == 2);
            Assert.That(result.Violations, Is.Zero);
            if (layout is "symmetric" or "locked")
            {
                Assert.That(result.Failures, Is.Zero);
                Assert.That(result.Passed, Is.Zero);
                Assert.That(result.Progress, Is.GreaterThan(0));
            }
            if (layout == "blocked") Assert.That(result.Passed, Is.Zero);
        }

        private static OrcaAgentInput[] ResearchLayout(string layout)
        {
            var left = Agent(1, new float2(-1.5f, 0), float2.zero, new float2(1, 0));
            var right = Agent(2, new float2(1.5f, 0), float2.zero, new float2(-1, 0));
            if (layout == "offset+") right.Position.y = .02f;
            if (layout == "offset-") right.Position.y = -.02f;
            if (layout == "radius") right.Radius = .36f;
            if (layout == "max-speed") right.MaxSpeed = .95f;
            if (layout == "preferred-speed") right.PreferredVelocity.x = -.95f;
            if (layout == "swapped") { left.Id = 2; right.Id = 1; }
            if (layout.StartsWith("locked", StringComparison.Ordinal))
                right = Locked(2, layout == "locked-left" ? .02f : layout == "locked-right" ? -.02f : 0f);
            if (layout == "gap") return new[] { left, Locked(2, -.9f), Locked(3, .9f) };
            if (layout == "blocked") return new[] { left, Locked(2, -.9f), Locked(3, 0), Locked(4, .9f) };
            return new[] { left, right };
        }

        private static OrcaAgentInput Locked(ulong id, float z) =>
            Agent(id, new float2(0, z), float2.zero, float2.zero, movement: OrcaMovement.Locked);

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [Category("OrcaCoordination")]
        public void ProgressCooperativePassing(bool swapIds, bool alreadyMoving)
        {
            var agents = ResearchLayout(swapIds ? "swapped" : "symmetric");
            if (alreadyMoving)
                for (int i = 0; i < agents.Length; i++) agents[i].Velocity = agents[i].PreferredVelocity;
            var strategy = new PassingIntent();
            string label = alreadyMoving ? "A-T2-moving" : swapIds ? "A-S1-swapped" : "A-S1";
            var result = RunProgress(label, agents, 2, intent: strategy.Apply);
            strategy.Report();
            Assert.That(strategy.Transitions, Is.EqualTo(2));
            Assert.That(result.Violations, Is.Zero);
            Assert.That(result.Failures, Is.Zero);
            Assert.That(result.Passed, Is.EqualTo(2));
            Assert.That(result.LateralChanges, Is.Zero);
        }

        [Test]
        [Category("OrcaCoordination")]
        public void ProgressPassingCancelsWhenCommandOrPairChanges()
        {
            var agents = ResearchLayout("symmetric");
            var strategy = new PassingIntent();
            var left = strategy.Apply(0, 0, agents, agents[0].PreferredVelocity);
            var right = strategy.Apply(0, 1, agents, agents[1].PreferredVelocity);
            Assert.That(math.length(left + right), Is.LessThan(1e-7));
            agents[1].PreferredVelocity = new float2(0, 1);
            Assert.That(strategy.Apply(1, 0, agents, agents[0].PreferredVelocity), Is.EqualTo(agents[0].PreferredVelocity));
            Assert.That(strategy.Transitions, Is.EqualTo(2));
            strategy = new PassingIntent();
            strategy.Apply(0, 0, ResearchLayout("symmetric"), new float2(1, 0));
            Assert.That(strategy.Apply(1, 0, new[] { agents[0] }, new float2(1, 0)), Is.EqualTo(new float2(1, 0)));
            Assert.That(strategy.Transitions, Is.EqualTo(2));
        }

        [TestCase("locked", false, 1)]
        [TestCase("locked", true, 1)]
        [TestCase("blocked", false, 0)]
        [Category("OrcaCoordination")]
        public void ProgressLockedBypass(string layout, bool alreadyMoving, int expected)
        {
            var agents = ResearchLayout(layout);
            if (alreadyMoving) agents[0].Velocity = agents[0].PreferredVelocity;
            var strategy = new LockedBypassIntent(layout == "blocked" ? 1.5f : float.PositiveInfinity);
            string label = layout == "blocked" ? "B-blocked" : alreadyMoving ? "B-T5-moving" : "B-S3";
            var result = RunProgress(label, agents, 2, intent: strategy.Apply);
            strategy.Report();
            Assert.That(result.Violations, Is.Zero);
            Assert.That(result.Failures, Is.Zero);
            Assert.That(result.Passed, Is.EqualTo(expected));
            Assert.That(strategy.Transitions, Is.EqualTo(expected == 0 ? 1 : 4));
        }

        // Test-only intent. Pin the pair and side once; never touch the ORCA result.
        private sealed class PassingIntent
        {
            private enum Phase { Pending, Passing, Finished }
            private Phase _phase;
            private ulong _first, _second;
            private float2 _axis, _side;
            private int _sampledTick = -1;
            private int _start = -1, _finish = -1, _changedSamples;
            internal int Transitions { get; private set; }

            internal float2 Apply(int step, int index, OrcaAgentInput[] snapshot, float2 preferred)
            {
                if (_sampledTick != step)
                {
                    _sampledTick = step;
                    if (_phase == Phase.Pending && snapshot.Length == 2)
                    {
                        int first = snapshot[0].Id < snapshot[1].Id ? 0 : 1;
                        var a = snapshot[first];
                        var b = snapshot[1 - first];
                        var axis = math.normalizesafe(b.Position - a.Position);
                        if (a.Movement == OrcaMovement.Cooperative && b.Movement == OrcaMovement.Cooperative &&
                            math.dot(math.normalizesafe(a.PreferredVelocity), axis) > .999f &&
                            math.dot(math.normalizesafe(b.PreferredVelocity), -axis) > .999f)
                        {
                            _first = a.Id;
                            _second = b.Id;
                            _axis = axis;
                            _side = new float2(-axis.y, axis.x);
                            _phase = Phase.Passing;
                            _start = step;
                            Transitions++;
                        }
                    }
                    if (_phase == Phase.Passing && ShouldRelease(step, snapshot))
                    {
                        _phase = Phase.Finished;
                        _finish = step;
                        Transitions++;
                    }
                }
                if (_phase != Phase.Passing) return preferred;
                _changedSamples++;
                var side = snapshot[index].Id == _first ? _side : -_side;
                return math.normalizesafe(preferred + side * (.35f * math.length(preferred))) * math.length(preferred);
            }

            private bool ShouldRelease(int step, OrcaAgentInput[] snapshot)
            {
                if (snapshot.Length != 2 || step - _start >= 150) return true;
                int first = snapshot[0].Id == _first ? 0 : 1;
                var a = snapshot[first];
                var b = snapshot[1 - first];
                return a.Id != _first || b.Id != _second ||
                    a.Movement != OrcaMovement.Cooperative || b.Movement != OrcaMovement.Cooperative ||
                    math.dot(math.normalizesafe(a.PreferredVelocity), _axis) < .999f ||
                    math.dot(math.normalizesafe(b.PreferredVelocity), -_axis) < .999f ||
                    math.dot(b.Position - a.Position, _axis) < -.8f;
            }

            internal void Report() => TestContext.WriteLine(
                $"passing start={_start} release={_finish} transitions={Transitions} changedSamples={_changedSamples}");
        }

        // Test-only bypass for a declared open patch or an analytically bounded corridor.
        private sealed class LockedBypassIntent
        {
            private readonly float _wall;
            private readonly float2[] _waypoints = new float2[3];
            private bool _evaluated, _active;
            private int _waypoint, _start, _finish = -1, _changedSamples;
            internal int Transitions { get; private set; }

            internal LockedBypassIntent(float wall) => _wall = wall;

            internal float2 Apply(int step, int index, OrcaAgentInput[] snapshot, float2 preferred)
            {
                if (index != 0) return preferred;
                if (!_evaluated)
                {
                    _evaluated = true;
                    _active = ChoosePath(snapshot, preferred);
                    _start = step;
                    Transitions++;
                    TestContext.WriteLine(_active ? "bypass activated" : "bypass rejected by geometry");
                }
                if (!_active) return preferred;
                var actor = snapshot[0];
                if (step - _start >= 150)
                {
                    _active = false;
                    _finish = step;
                    Transitions++;
                    return preferred;
                }
                if (math.distance(actor.Position, _waypoints[_waypoint]) <= .015f)
                {
                    _waypoint++;
                    Transitions++;
                    if (_waypoint == _waypoints.Length)
                    {
                        _active = false;
                        _finish = step;
                        return preferred;
                    }
                }
                _changedSamples++;
                float2 offset = _waypoints[_waypoint] - actor.Position;
                return math.normalizesafe(offset) * math.min(math.length(preferred), math.length(offset) / Dt);
            }

            private bool ChoosePath(OrcaAgentInput[] snapshot, float2 preferred)
            {
                var actor = snapshot[0];
                var direction = math.normalizesafe(preferred);
                var side = new float2(-direction.y, direction.x);
                var blocker = snapshot[1];
                for (int sideIndex = 0; sideIndex < 2; sideIndex++)
                {
                    float2 lateral = side * (sideIndex == 0 ? .9f : -.9f);
                    BuildBypassWaypoints(_waypoints, blocker.Position, direction, lateral);
                    float2 from = actor.Position;
                    bool clear = true;
                    foreach (var to in _waypoints)
                    {
                        clear &= !WallViolation(from, to, actor.Radius, _wall);
                        for (int i = 1; i < snapshot.Length; i++)
                        {
                            var other = snapshot[i];
                            double radius = (double)actor.Radius + other.Radius + .01;
                            clear &= other.Movement == OrcaMovement.Locked &&
                                OrcaSolver.MinimumSeparationSquared((double2)other.Position - from,
                                    (double2)to - from, 1) > radius * radius;
                        }
                        from = to;
                    }
                    if (clear) return true;
                }
                return false;
            }

            internal void Report() => TestContext.WriteLine(
                $"bypass transitions={Transitions} release={_finish} changedSamples={_changedSamples}");
        }

        private static void BuildBypassWaypoints(float2[] waypoints, float2 obstacle, float2 forward, float2 lateral)
        {
            waypoints[0] = obstacle - forward * .85f + lateral;
            waypoints[1] = obstacle + forward * .85f + lateral;
            waypoints[2] = obstacle + forward * 1.5f;
        }

        private sealed class ProgressResult
        {
            internal float Progress;
            internal int Passed, Failures, Violations, LateralChanges, LongestStagnation;
            internal int RejectedApplications, StaticViolations;
            internal double MinSeparation = double.PositiveInfinity, SpeedDeviation;
        }

        private static ProgressResult RunProgress(string label, OrcaAgentInput[] agents, float horizon, bool trace = false,
            Func<int, int, OrcaAgentInput[], float2, float2> intent = null, int neighborOrder = 0,
            float? corridorHalfWidth = null, Func<int, int, float2, float2, bool> staticSegmentClear = null)
        {
            var initial = (OrcaAgentInput[])agents.Clone();
            var intentSnapshot = intent == null ? null : new OrcaAgentInput[agents.Length];
            var velocities = new float2[agents.Length];
            var ends = new float2[agents.Length];
            var passSteps = new int[agents.Length];
            var stagnant = new int[agents.Length];
            var sides = new int[agents.Length];
            var statuses = new SortedDictionary<OrcaSolveStatus, int>();
            var result = new ProgressResult();
            using var owned = new NativeArray<OrcaAgentInput>(agents.Length - 1, Allocator.Temp);
            var neighbors = owned;
            using var scratch = new NativeArray<OrcaConstraint>(neighbors.Length, Allocator.Temp);
            var settings = Settings(neighbors.Length);
            settings.TimeHorizon = horizon;
            // For the row layouts, the corridor restricts centers to |z| <= 1.15.
            float wall = corridorHalfWidth ??
                (label is "gap" or "blocked" or "A-blocked" or "B-blocked" ? 1.5f : float.PositiveInfinity);
            for (int step = 0; step < ResearchSteps; step++)
            {
                settings.Epoch = (ulong)step;
                for (int i = 0; i < agents.Length; i++)
                {
                    agents[i].Epoch = settings.Epoch;
                    agents[i].PreferredVelocity = initial[i].PreferredVelocity;
                }
                if (intent != null)
                {
                    Array.Copy(agents, intentSnapshot, agents.Length);
                    for (int i = 0; i < agents.Length; i++)
                        agents[i].PreferredVelocity = intent(step, i, intentSnapshot, initial[i].PreferredVelocity);
                }
                for (int i = 0; i < agents.Length; i++)
                {
                    int count = 0;
                    for (int slot = 0; slot < agents.Length; slot++)
                    {
                        int j = label == "reversed" || neighborOrder == 1 ? agents.Length - slot - 1 :
                            neighborOrder == 2 ? (slot + 2) % agents.Length : slot;
                        if (i != j) neighbors[count++] = agents[j];
                    }
                    var solved = OrcaSolver.Solve(agents[i], neighbors.AsReadOnly(), settings, scratch);
                    statuses.TryGetValue(solved.Status, out int frequency);
                    statuses[solved.Status] = frequency + 1;
                    if (solved.Status == OrcaSolveStatus.Solved) CheckReference(agents[i], solved, scratch);
                    else if (solved.Status != OrcaSolveStatus.Locked) result.Failures++;
                    velocities[i] = solved.Velocity;
                    ends[i] = agents[i].Position + Dt * velocities[i];
                    if (staticSegmentClear != null && !staticSegmentClear(step, i, agents[i].Position, ends[i]))
                    {
                        // Used only in a fixture with one mover and known stationary obstacles.
                        // The subsequent simultaneous sweep still checks the actual stop decision.
                        ends[i] = agents[i].Position;
                        velocities[i] = float2.zero;
                        result.RejectedApplications++;
                    }
                    if (agents[i].Movement == OrcaMovement.Locked)
                        Assert.That(ends[i], Is.EqualTo(initial[i].Position));
                    var forward = math.normalizesafe(initial[i].PreferredVelocity);
                    float progressSpeed = math.dot(velocities[i], forward);
                    float lateralSpeed = forward.x * velocities[i].y - forward.y * velocities[i].x;
                    int side = math.abs(lateralSpeed) <= .01f ? 0 : lateralSpeed > 0 ? 1 : -1;
                    if (side != 0)
                    {
                        if (sides[i] != 0 && sides[i] != side) result.LateralChanges++;
                        sides[i] = side;
                    }
                    if (agents[i].Movement != OrcaMovement.Locked)
                    {
                        result.SpeedDeviation += math.distance(initial[i].PreferredVelocity, solved.Velocity);
                        stagnant[i] = progressSpeed < .01f ? stagnant[i] + 1 : 0;
                        result.LongestStagnation = math.max(result.LongestStagnation, stagnant[i]);
                    }
                    if (trace && i == 0 && (step < 3 || step % 30 == 0 || step == ResearchSteps - 1))
                    {
                        double2 relativePosition = (double2)agents[1].Position - agents[0].Position;
                        double2 relativeVelocity = (double2)agents[0].Velocity - agents[1].Velocity;
                        double min = math.sqrt(OrcaSolver.MinimumSeparationSquared(relativePosition, relativeVelocity, horizon));
                        var line = scratch[0];
                        double predictedIfNeighborMaintainsVelocity = math.sqrt(OrcaSolver.MinimumSeparationSquared(relativePosition,
                            (double2)solved.Velocity - agents[1].Velocity, horizon));
                        TestContext.WriteLine(FormattableString.Invariant(
                            $"trace {label} t={step} pos={agents[0].Position} actual={agents[0].Velocity} pref={agents[0].PreferredVelocity} resolved={solved.Velocity} relativeP={relativePosition} relativeV={relativeVelocity} linePoint={line.Point} normal={line.Normal} n={solved.ConstraintCount} status={solved.Status} currentTtcMin={min:F8} unilateralMin={predictedIfNeighborMaintainsVelocity:F8} forwardSpeed={progressSpeed:F7} lateralSpeed={lateralSpeed:F7} stagnant={stagnant[i]}"));
                    }
                }
                for (int i = 0; i < agents.Length; i++)
                {
                    if (WallViolation(agents[i].Position, ends[i], agents[i].Radius, wall) ||
                        staticSegmentClear != null && !staticSegmentClear(step, i, agents[i].Position, ends[i]))
                    {
                        result.StaticViolations++;
                        result.Violations++;
                    }
                    for (int j = 0; j < i; j++)
                    {
                        double2 start = (double2)agents[i].Position - agents[j].Position;
                        double2 travel = (double2)ends[i] - ends[j] - start;
                        double square = math.lengthsq(travel);
                        double t = square == 0 ? 0 : math.clamp(-math.dot(start, travel) / square, 0, 1);
                        double distance = math.length(start + travel * t);
                        result.MinSeparation = math.min(result.MinSeparation, distance);
                        if (distance + SafetyTolerance < (double)agents[i].Radius + agents[j].Radius) result.Violations++;
                    }
                }
                for (int i = 0; i < agents.Length; i++)
                {
                    agents[i].Position = ends[i];
                    agents[i].Velocity = velocities[i];
                    float progress = math.dot(ends[i] - initial[i].Position, math.normalizesafe(initial[i].PreferredVelocity));
                    if (passSteps[i] == 0 && progress >= PassageDistance)
                    {
                        passSteps[i] = step + 1;
                        result.Passed++;
                    }
                }
            }
            result.Progress = math.dot(agents[0].Position - initial[0].Position, math.normalizesafe(initial[0].PreferredVelocity));
            TestContext.WriteLine(FormattableString.Invariant(
                $"summary {label} horizon={horizon} pass={result.Passed} steps={string.Join("/", passSteps)} progress={result.Progress:F6} min={result.MinSeparation:F8} violations={result.Violations} static={result.StaticViolations} applyRejected={result.RejectedApplications} failure={result.Failures} lateral={result.LateralChanges} stagnant={result.LongestStagnation} deviationSum={result.SpeedDeviation:F5} neighbors={neighbors.Length} statuses={string.Join("/", statuses)}"));
            return result;
        }
    }
}
