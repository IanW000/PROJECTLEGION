using System;
using System.Collections.Generic;
using NUnit.Framework;
using ProjectLegion.Benchmarks.Orca;
using Unity.Mathematics;

namespace ProjectLegion.MovementBenchmark.Tests
{
    public sealed partial class OrcaSolverTests
    {
        // Mathematical correctness remains in the original T tests. These two green witnesses
        // assert the observed limitation while the original failing passage requirements stay intact.
        [TestCase("symmetric", 1.094174f)]
        [TestCase("locked", .761164f)]
        [Category("OrcaKnownLimitations")]
        public void LifecycleKnownLimitationRemainsSafeAndBelowPassage(string layout, float expected)
        {
            var run = RunProgress(layout, ResearchLayout(layout), 2);
            Assert.That(run.Passed, Is.Zero);
            Assert.That(run.Progress, Is.EqualTo(expected).Within(.0001f));
            Assert.That(run.Failures + run.Violations, Is.Zero);
        }

        [TestCase("three")]
        [TestCase("third")]
        [TestCase("groups")]
        [TestCase("groups-offset")]
        [TestCase("opposite-sides")]
        [TestCase("opposite-sides-low-speed")]
        [Category("OrcaCoordination")]
        public void LifecycleMultiConflictOrdering(string name)
        {
            ProgressResult baseline = null;
            for (int order = 0; order < 3; order++)
            {
                var agents = MultiConflictInput(name);
                var state = new PairArbitration(agents.Length);
                var stamps = new Stamp[agents.Length];
                for (int i = 0; i < stamps.Length; i++) stamps[i] = new Stamp(agents[i].Id);
                int current = -1;
                ProgressResult run = RunProgress($"multi-{name}-{order}", agents, 2, trace: order == 0, neighborOrder: order,
                    intent: (step, index, snapshot, preferred) =>
                    {
                        if (step != current)
                        {
                            current = step;
                            state.Update(step, snapshot, stamps, order);
                        }
                        return state.Intent(index, preferred);
                    });
                state.Report();
                Assert.That(state.Activated, Is.GreaterThan(0));
                Assert.That(state.Reactivation, Is.Zero);
                Assert.That(state.PeakCandidates, Is.GreaterThan(1));
                if (name.StartsWith("opposite-sides", StringComparison.Ordinal))
                    Assert.That(state.OpposedCandidates, Is.GreaterThan(0));
                Assert.That(run.Violations, Is.Zero);
                Assert.That(run.Failures, Is.Zero);
                if (baseline != null)
                {
                    Assert.That(run.Passed, Is.EqualTo(baseline.Passed));
                    Assert.That(run.Progress, Is.EqualTo(baseline.Progress).Within(1e-7f));
                    Assert.That(run.MinSeparation, Is.EqualTo(baseline.MinSeparation).Within(1e-7));
                    Assert.That(run.LateralChanges, Is.EqualTo(baseline.LateralChanges));
                }
                else baseline = run;
            }
        }

        private static OrcaAgentInput[] MultiConflictInput(string name)
        {
            if (name.StartsWith("opposite-sides", StringComparison.Ordinal))
                return new[]
                {
                    Agent(1, float2.zero, float2.zero, new float2(name == "opposite-sides" ? .5f : .4f, 0)),
                    Agent(2, new float2(1.15f, 0), float2.zero, new float2(-1, 0)),
                    Agent(3, new float2(-1.15f, 0), float2.zero, new float2(1, 0))
                };
            if (name.StartsWith("groups", StringComparison.Ordinal))
            {
                var agents = new OrcaAgentInput[6];
                for (int i = 0; i < 3; i++)
                {
                    agents[i] = Agent((ulong)i + 1, new float2(-1.5f, (i - 1) * .85f), float2.zero, new float2(1, 0));
                    agents[i + 3] = Agent((ulong)i + 4, new float2(1.5f, (i - 1) * .85f +
                        (name == "groups-offset" ? .14f : 0)), float2.zero, new float2(-1, 0));
                }
                return agents;
            }
            var right = name == "three" ? new float2(1.1f, .85f) : new float2(1.15f, .50f);
            var bottom = name == "third" ? new float2(-1f, -.8f) : new float2(1.15f, -.50f);
            return new[]
            {
                Agent(1, new float2(-1.4f, 0), float2.zero, new float2(1, 0)),
                Agent(2, right, float2.zero, -math.normalize(right)),
                Agent(3, bottom, float2.zero, -math.normalize(bottom))
            };
        }

        [TestCase("separated", LeaseState.Passed)]
        [TestCase("vanished", LeaseState.Stale)]
        [TestCase("reused", LeaseState.Stale)]
        [TestCase("command-a", LeaseState.Stale)]
        [TestCase("command-b", LeaseState.Stale)]
        [TestCase("target", LeaseState.Stale)]
        [TestCase("locked", LeaseState.Stale)]
        [TestCase("timeout", LeaseState.Unresolved)]
        [Category("OrcaCoordination")]
        public void LifecyclePassingLeaseEndsForExplicitReason(string change, LeaseState expected)
        {
            var agents = ResearchLayout("symmetric");
            var stamps = new[] { new Stamp(1), new Stamp(2) };
            var state = new PairArbitration(2);
            state.Update(0, agents, stamps, 0);
            Assert.That(state.Active.Count, Is.EqualTo(1));
            var side = state.Intent(0, agents[0].PreferredVelocity);
            state.Update(149, agents, stamps, 1);
            Assert.That(state.Intent(0, agents[0].PreferredVelocity), Is.EqualTo(side));
            TestContext.WriteLine($"lease input={change} before={stamps[0]}/{stamps[1]} tick=149");
            switch (change)
            {
                case "separated": agents[1].Position = new float2(-3, 0); break;
                case "vanished": Array.Resize(ref agents, 1); Array.Resize(ref stamps, 1); break;
                case "reused": stamps[1].Generation++; break;
                case "command-a": stamps[0].Command++; break;
                case "command-b": stamps[1].Command++; break;
                case "target": stamps[1].Target++; break;
                case "locked": agents[1].Movement = OrcaMovement.Locked; break;
            }
            state.Update(150, agents, stamps, 2);
            Assert.That(state.LastRelease, Is.EqualTo(expected));
            Assert.That(state.Intent(0, agents[0].PreferredVelocity), Is.EqualTo(agents[0].PreferredVelocity));
            // Same unresolved lease cannot immediately choose another side.
            if (change == "timeout")
            {
                state.Update(151, agents, stamps, 0);
                state.Update(179, agents, stamps, 0);
                Assert.That(state.Activated, Is.EqualTo(1));
            }
            TestContext.WriteLine($"lease after={string.Join("/", stamps)} tick=150 release={state.LastRelease}");
            state.Report();
        }

        private struct Stamp : IEquatable<Stamp>
        {
            internal readonly ulong Id;
            internal int Generation, Command, Target;
            internal Stamp(ulong id) { Id = id; Generation = Command = Target = 1; }
            public bool Equals(Stamp other) => Id == other.Id && Generation == other.Generation &&
                Command == other.Command && Target == other.Target;
            public override string ToString() => $"{Id}:{Generation}/{Command}/{Target}";
        }

        public enum LeaseState { None, Active, Passed, Stale, Unresolved, Blocked, InvalidGeometry, NoObstacle }

        [TestCase(1)]
        [TestCase(-1)]
        [TestCase(0)]
        [Category("OrcaCoordination")]
        public void LifecycleBypassPassageAndBlocked(int side)
        {
            var agents = ResearchLayout(side == 0 ? "blocked" : "locked");
            var stamp = new Stamp(1);
            var geometry = new BypassGeometry(1, side == 1 ? -.75f : -1.5f, side == -1 ? .75f : 1.5f);
            var state = new BypassLease();
            var run = RunProgress($"bypass-side-{side}", agents, 2, corridorHalfWidth: 1.5f,
                intent: (step, index, snapshot, preferred) => index == 0 ?
                    state.Update(step, snapshot, stamp, geometry, preferred) : preferred);
            state.Report();
            Assert.That(state.SelectedSide, Is.EqualTo(side));
            Assert.That(state.State, Is.EqualTo(side == 0 ? LeaseState.Blocked : LeaseState.Passed));
            Assert.That(run.Passed, Is.EqualTo(side == 0 ? 0 : 1));
            Assert.That(run.Failures + run.Violations, Is.Zero);
            Assert.That(state.ExecutedBoundaryViolations, Is.Zero);
        }

        [TestCase("wall", LeaseState.InvalidGeometry)]
        [TestCase("new-obstacle", LeaseState.InvalidGeometry)]
        [TestCase("obstacle-gone", LeaseState.NoObstacle)]
        [TestCase("command", LeaseState.Stale)]
        [TestCase("target", LeaseState.Stale)]
        [TestCase("waypoint", LeaseState.InvalidGeometry)]
        [TestCase("timeout", LeaseState.Unresolved)]
        [Category("OrcaCoordination")]
        public void LifecycleBypassRejectsStaleCertificate(string change, LeaseState expected)
        {
            var agents = ResearchLayout("locked");
            var stamp = new Stamp(1);
            var geometry = new BypassGeometry(1, -1.5f, 1.5f);
            var bypass = new BypassLease();
            var preferred = agents[0].PreferredVelocity;
            Assert.That(bypass.Update(0, agents, stamp, geometry, preferred), Is.Not.EqualTo(preferred));
            Assert.That(bypass.State, Is.EqualTo(LeaseState.Active));
            TestContext.WriteLine($"bypass prior command={stamp} geometry={geometry.Epoch} side={bypass.SelectedSide}");
            // These are explicit controlled snapshots for lifecycle causality, not simulated wall changes.
            switch (change)
            {
                case "wall": geometry = new BypassGeometry(2, -1.5f, .75f); break;
                case "new-obstacle": Array.Resize(ref agents, 3);
                    agents[2] = Agent(3, new float2(0, .9f), float2.zero, float2.zero, movement: OrcaMovement.Locked);
                    geometry = new BypassGeometry(2, -1.5f, 1.5f);
                    break;
                case "obstacle-gone": Array.Resize(ref agents, 1);
                    geometry = new BypassGeometry(2, -1.5f, 1.5f);
                    break;
                case "command": stamp.Command++; break;
                case "target": stamp.Target++; break;
                case "waypoint": geometry = new BypassGeometry(2, -1.5f, 1.5f, unavailableAfter: 1f); break;
            }
            int boundary = change == "timeout" ? 150 : 1;
            if (change == "timeout")
                Assert.That(bypass.Update(149, agents, stamp, geometry, preferred), Is.Not.EqualTo(preferred));
            Assert.That(bypass.Update(boundary, agents, stamp, geometry, preferred), Is.EqualTo(preferred));
            Assert.That(bypass.State, Is.EqualTo(expected));
            Assert.That(bypass.Update(boundary + 1, agents, stamp, geometry, preferred), Is.EqualTo(preferred));
            Assert.That(bypass.Activations, Is.EqualTo(1));
            TestContext.WriteLine($"bypass next command={stamp} geometry={geometry.Epoch} outcome={bypass.State} tick={boundary}");
        }

        [Test]
        [Category("OrcaCoordination")]
        public void LifecycleWallChangeRevokesIntentBeforeNextIntegratedStep()
        {
            const int closureTick = 8;
            var agents = ResearchLayout("locked");
            var stamp = new Stamp(1);
            var bypass = new BypassLease();
            var open = new BypassGeometry(1, -1.5f, 1.5f);
            var wall = new BypassGeometry(2, -1.5f, .75f);
            var run = RunProgress("bypass-wall-live", agents, 2,
                intent: (step, index, snapshot, preferred) =>
                {
                    if (index != 0) return preferred;
                    if (step == closureTick)
                        TestContext.WriteLine($"moving wall test tick={step} pos={snapshot[0].Position} " +
                            $"actual={snapshot[0].Velocity} command={stamp} geometry=1->2");
                    return bypass.Update(step, snapshot, stamp, step < closureTick ? open : wall, preferred);
                },
                staticSegmentClear: (step, index, from, to) =>
                {
                    var geometry = step < closureTick ? open : wall;
                    return geometry.Contains(from, agents[index].Radius) && geometry.Contains(to, agents[index].Radius);
                });
            bypass.Report();
            Assert.That(bypass.State, Is.EqualTo(LeaseState.InvalidGeometry));
            Assert.That(bypass.Activations, Is.EqualTo(1));
            Assert.That(run.RejectedApplications, Is.GreaterThan(0));
            Assert.That(run.Violations + run.Failures, Is.Zero);
        }

        private readonly struct BypassGeometry
        {
            internal readonly int Epoch;
            internal readonly float Lower, Upper, UnavailableAfter;
            internal BypassGeometry(int epoch, float lower, float upper, float unavailableAfter = float.PositiveInfinity)
            {
                Epoch = epoch;
                Lower = lower;
                Upper = upper;
                UnavailableAfter = unavailableAfter;
            }

            internal bool Contains(float2 center, float radius) =>
                center.y - radius >= Lower - SafetyTolerance && center.y + radius <= Upper + SafetyTolerance &&
                center.x + radius <= UnavailableAfter;
        }

        private sealed class BypassLease
        {
            private readonly float2[] _waypoints = new float2[3];
            private Stamp _stamp;
            private ulong _obstacle;
            private int _waypoint, _start, _finish = -1, _geometryEpoch, _changes;
            internal int SelectedSide, Activations, ExecutedBoundaryViolations;
            internal LeaseState State;

            internal float2 Update(int step, OrcaAgentInput[] snapshot, Stamp stamp, BypassGeometry geometry, float2 preferred)
            {
                var actor = snapshot[0];
                if (!geometry.Contains(actor.Position, actor.Radius)) ExecutedBoundaryViolations++;
                if (State == LeaseState.None)
                {
                    _geometryEpoch = geometry.Epoch;
                    _stamp = stamp;
                    _start = step;
                    if (snapshot.Length < 2) return End(step, LeaseState.NoObstacle, preferred);
                    var obstacle = snapshot[1];
                    _obstacle = obstacle.Id;
                    var forward = math.normalizesafe(preferred);
                    var left = new float2(-forward.y, forward.x);
                    for (int side = 1; side >= -1; side -= 2)
                    {
                        BuildBypassWaypoints(_waypoints, obstacle.Position, forward, left * (.9f * side));
                        if (!Clear(snapshot, geometry)) continue;
                        SelectedSide = side;
                        State = LeaseState.Active;
                        Activations++;
                        break;
                    }
                    if (State != LeaseState.Active) return End(step, LeaseState.Blocked, preferred);
                }
                if (State != LeaseState.Active) return preferred;
                if (!_stamp.Equals(stamp)) return End(step, LeaseState.Stale, preferred);
                if (Array.FindIndex(snapshot, agent => agent.Id == _obstacle && agent.Movement == OrcaMovement.Locked) < 0)
                    return End(step, LeaseState.NoObstacle, preferred);
                _geometryEpoch = geometry.Epoch;
                if (!Clear(snapshot, geometry)) return End(step, LeaseState.InvalidGeometry, preferred);
                if (step - _start >= 150) return End(step, LeaseState.Unresolved, preferred);
                if (math.distance(actor.Position, _waypoints[_waypoint]) <= .015f)
                {
                    _waypoint++;
                    if (_waypoint == _waypoints.Length) return End(step, LeaseState.Passed, preferred);
                }
                _changes++;
                float2 offset = _waypoints[_waypoint] - actor.Position;
                return math.normalizesafe(offset) * math.min(math.length(preferred), math.length(offset) / Dt);
            }

            private bool Clear(OrcaAgentInput[] snapshot, BypassGeometry geometry)
            {
                var actor = snapshot[0];
                float2 from = actor.Position;
                for (int i = _waypoint; i < _waypoints.Length; i++)
                {
                    float2 to = _waypoints[i];
                    if (!geometry.Contains(from, actor.Radius) || !geometry.Contains(to, actor.Radius)) return false;
                    for (int j = 1; j < snapshot.Length; j++)
                    {
                        double radius = (double)actor.Radius + snapshot[j].Radius + .01;
                        if (snapshot[j].Movement != OrcaMovement.Locked ||
                            OrcaSolver.MinimumSeparationSquared((double2)snapshot[j].Position - from, (double2)to - from, 1)
                            <= radius * radius) return false;
                    }
                    from = to;
                }
                return true;
            }

            private float2 End(int step, LeaseState status, float2 preferred)
            {
                State = status;
                _finish = step;
                return preferred;
            }

            internal void Report() => TestContext.WriteLine($"bypass state={State} side={SelectedSide} " +
                $"geometry={_geometryEpoch} activated={Activations} release={_finish} waypoint={_waypoint} changed={_changes}");
        }

        private sealed class PairLease
        {
            internal Stamp A, B;
            internal float2 Axis, Side;
            internal int Start;
        }

        // A deterministic test matching, with at most one pair contributing intent to each unit.
        // A terminal pair is suppressed for this bounded trial until its version changes.
        private sealed class PairArbitration
        {
            private const int Lifetime = 150;
            private readonly float2[] _sides;
            private readonly bool[] _claimed;
            private readonly List<(int A, int B, double Time)> _candidates = new List<(int, int, double)>();
            private readonly List<PairLease> _terminal = new List<PairLease>();
            private readonly List<PairLease> _cooldown = new List<PairLease>();
            internal readonly List<PairLease> Active = new List<PairLease>();
            internal int Activated, Reactivation, PeakCandidates, PeakActive, Rejected, OpposedCandidates, Stale, TimedOut;
            internal LeaseState LastRelease;

            internal PairArbitration(int capacity)
            {
                _sides = new float2[capacity];
                _claimed = new bool[capacity];
            }

            internal void Update(int step, OrcaAgentInput[] agents, Stamp[] stamps, int order)
            {
                Array.Clear(_claimed, 0, _claimed.Length);
                Array.Clear(_sides, 0, _sides.Length);
                _cooldown.Clear();
                for (int i = Active.Count - 1; i >= 0; i--)
                {
                    var lease = Active[i];
                    int a = IndexOf(stamps, lease.A);
                    int b = IndexOf(stamps, lease.B);
                    LeaseState release;
                    if (a < 0 || b < 0 || agents[a].Movement != OrcaMovement.Cooperative ||
                        agents[b].Movement != OrcaMovement.Cooperative) release = LeaseState.Stale;
                    else if (math.dot(agents[b].Position - agents[a].Position, lease.Axis) < -.8f)
                        release = LeaseState.Passed;
                    else if (step - lease.Start >= Lifetime) release = LeaseState.Unresolved;
                    else
                    {
                        Assign(a, b, lease.Side);
                        continue;
                    }
                    Active.RemoveAt(i);
                    _terminal.Add(lease);
                    _cooldown.Add(lease);
                    LastRelease = release;
                    if (release == LeaseState.Stale) Stale++;
                    if (release == LeaseState.Unresolved) TimedOut++;
                    TestContext.WriteLine($"pair release tick={step} {lease.A}/{lease.B} {release}");
                }

                _candidates.Clear();
                for (int k = 0; k < agents.Length; k++)
                for (int j = 0; j < k; j++)
                {
                    int a = Permute(j, agents.Length, order);
                    int b = Permute(k, agents.Length, order);
                    if (stamps[a].Id > stamps[b].Id) (a, b) = (b, a);
                    if (agents[a].Movement != OrcaMovement.Cooperative || agents[b].Movement != OrcaMovement.Cooperative)
                        continue;
                    double2 p = (double2)agents[b].Position - agents[a].Position;
                    double2 v = (double2)agents[a].PreferredVelocity - agents[b].PreferredVelocity;
                    double closing = math.dot(p, v);
                    double speed = math.lengthsq(v);
                    if (closing <= 0 || speed == 0) continue;
                    double time = math.min(2, closing / speed);
                    double limit = (double)agents[a].Radius + agents[b].Radius + .075;
                    if (math.lengthsq(p - v * time) < limit * limit)
                        _candidates.Add((a, b, time));
                }
                _candidates.Sort((x, y) =>
                {
                    int byTime = x.Time.CompareTo(y.Time);
                    if (byTime != 0) return byTime;
                    int byFirst = stamps[x.A].Id.CompareTo(stamps[y.A].Id);
                    return byFirst != 0 ? byFirst : stamps[x.B].Id.CompareTo(stamps[y.B].Id);
                });
                PeakCandidates = math.max(PeakCandidates, _candidates.Count);
                foreach (var c in _candidates)
                {
                    if (_terminal.Exists(p => p.A.Equals(stamps[c.A]) && p.B.Equals(stamps[c.B]))) continue;
                    if (_cooldown.Exists(p => p.A.Id == stamps[c.A].Id || p.B.Id == stamps[c.A].Id ||
                        p.A.Id == stamps[c.B].Id || p.B.Id == stamps[c.B].Id)) continue;
                    float2 axis = math.normalizesafe(agents[c.B].Position - agents[c.A].Position);
                    float2 side = new float2(-axis.y, axis.x);
                    if (_claimed[c.A] || _claimed[c.B])
                    {
                        Rejected++;
                        if (math.dot(_sides[c.A], side) < 0 || math.dot(_sides[c.B], -side) < 0) OpposedCandidates++;
                        continue;
                    }
                    if (_terminal.Exists(p => p.A.Id == stamps[c.A].Id && p.B.Id == stamps[c.B].Id)) Reactivation++;
                    Active.Add(new PairLease { A = stamps[c.A], B = stamps[c.B], Axis = axis, Side = side, Start = step });
                    Assign(c.A, c.B, side);
                    Activated++;
                    TestContext.WriteLine($"pair start tick={step} {stamps[c.A]}/{stamps[c.B]} projectedClosest={c.Time:F4} side={side}");
                }
                PeakActive = math.max(PeakActive, Active.Count);
            }

            private static int Permute(int index, int count, int order) =>
                order == 1 ? count - index - 1 : order == 2 ? (index + 2) % count : index;

            private static int IndexOf(Stamp[] stamps, Stamp expected)
            {
                for (int i = 0; i < stamps.Length; i++) if (stamps[i].Equals(expected)) return i;
                return -1;
            }

            private void Assign(int a, int b, float2 side)
            {
                _claimed[a] = _claimed[b] = true;
                _sides[a] = side;
                _sides[b] = -side;
            }

            internal float2 Intent(int index, float2 preferred)
            {
                return !_claimed[index] ? preferred :
                    math.normalizesafe(preferred + _sides[index] * (.35f * math.length(preferred))) * math.length(preferred);
            }

            internal void Report() => TestContext.WriteLine($"pairs peakCandidates={PeakCandidates} peakActive={PeakActive} " +
                $"activated={Activated} rejected={Rejected} opposed={OpposedCandidates} reactivated={Reactivation} " +
                $"stale={Stale} timeout={TimedOut} terminal={_terminal.Count} activeEnd={Active.Count}");
        }
    }
}
