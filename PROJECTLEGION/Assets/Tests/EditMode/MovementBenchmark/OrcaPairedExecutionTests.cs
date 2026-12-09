using System;
using NUnit.Framework;
using ProjectLegion.Benchmarks.Orca;
using Unity.Collections;
using Unity.Mathematics;

namespace ProjectLegion.MovementBenchmark.Tests
{
    public sealed partial class OrcaSolverTests
    {
        private enum CandidateSource { Orca, WallRejected, Revoked, ChangedOwner }
        private enum BatchResult { Applied, UnsafeBatch, WallViolation, StaleBatch, UnknownOwner }

        private struct ApplyStamp
        {
            internal int Geometry, Command, Entity, Snapshot, Owner;

            internal bool Matches(ApplyStamp other) =>
                Geometry == other.Geometry && Command == other.Command && Entity == other.Entity &&
                Snapshot == other.Snapshot && Owner == other.Owner;

            public override string ToString() => $"geo={Geometry}/cmd={Command}/entity={Entity}/snap={Snapshot}/owner={Owner}";
        }

        private struct Candidate
        {
            internal float2 Displacement;
            internal CandidateSource Source;
            internal ApplyStamp Stamp;
            internal bool Known;
        }

        [Test, Category("OrcaExecutionSafety")]
        public void PairedE1BothExecuteAndPass()
        {
            for (int order = 0; order < 3; order++)
            {
                var agents = ResearchLayout("symmetric");
                foreach (int i in new[] { 0, 1 }) agents[i].Velocity = agents[i].PreferredVelocity;
                var initial = (OrcaAgentInput[])agents.Clone();
                var stamps = new ApplyStamp[2];
                double minimum = double.PositiveInfinity;
                for (int tick = 0; tick < 180; tick++)
                {
                    for (int i = 0; i < 2; i++) agents[i].Epoch = (ulong)tick;
                    stamps[0].Snapshot = stamps[1].Snapshot = tick;
                    // Intent and actual velocities already belong to a single immutable tick.
                    var planned = SolvePair(agents, stamps, order);
                    var outcome = ApplyPair(agents, planned, stamps, double.PositiveInfinity, order, out double distance);
                    Assert.That(outcome, Is.EqualTo(BatchResult.Applied));
                    minimum = math.min(minimum, distance);
                }
                Assert.That(agents[0].Position.x - initial[0].Position.x, Is.GreaterThanOrEqualTo(2.5f));
                Assert.That(initial[1].Position.x - agents[1].Position.x, Is.GreaterThanOrEqualTo(2.5f));
                Assert.That(agents[0].Position.x, Is.GreaterThan(agents[1].Position.x));
                TestContext.WriteLine(FormattableString.Invariant(
                    $"E1 order={order} min={minimum:F9} final={agents[0].Position}/{agents[1].Position}"));
            }
        }

        [Test, Category("OrcaExecutionSafety")]
        public void PairedE2WallRejectionBreaksCooperativeExecution()
        {
            CheckModifiedBatch("E2", CandidateSource.WallRejected, expected: BatchResult.UnsafeBatch);
        }

        [Test, Category("OrcaExecutionSafety")]
        public void PairedE3CommandRevocationBreaksCooperativeExecution()
        {
            CheckModifiedBatch("E3", CandidateSource.Revoked, expected: BatchResult.UnsafeBatch);
        }

        [TestCase(false), TestCase(true), Category("OrcaExecutionSafety")]
        public void PairedE4OwnerChangeRequiresKnownValidatedDisplacement(bool known)
        {
            CheckModifiedBatch(known ? "E4-known" : "E4-unknown", CandidateSource.ChangedOwner,
                expected: known ? BatchResult.Applied : BatchResult.UnknownOwner, known: known);
        }

        [TestCase("geometry"), TestCase("command"), TestCase("identity"), TestCase("snapshot"), Category("OrcaExecutionSafety")]
        public void PairedE5StaleTokensRejectEntireBatch(string changed)
        {
            for (int order = 0; order < 3; order++)
            {
                var agents = SameDirectionPair();
                var before = (OrcaAgentInput[])agents.Clone();
                var stamps = new ApplyStamp[2];
                var planned = SolvePair(agents, stamps, order);
                switch (changed)
                {
                    case "geometry": stamps[0].Geometry++; stamps[1].Geometry++; break;
                    case "command": stamps[1].Command++; break;
                    case "identity": stamps[1].Entity++; break;
                    case "snapshot": stamps[0].Snapshot++; stamps[1].Snapshot++; break;
                }
                var outcome = ApplyPair(agents, planned, stamps, double.PositiveInfinity, order, out _);
                Assert.That(outcome, Is.EqualTo(BatchResult.StaleBatch));
                Assert.That(agents, Is.EqualTo(before));
                TestContext.WriteLine($"E5 {changed} order={order} planned={planned[1].Stamp} current={stamps[1]} result={outcome}");
            }
        }

        [Test, Category("OrcaExecutionSafety")]
        public void PairedContinuousOracleDetectsInteriorCrossingAndWall()
        {
            var p = new double2(1, .2);
            var d = new double2(-2, 0);
            Assert.That(math.length(p), Is.GreaterThan(.7));
            Assert.That(math.length(p + d), Is.GreaterThan(.7));
            Assert.That(CandidateMinDistance(p, d), Is.EqualTo(.2).Within(1e-12));
            Assert.That(ReferenceMinDistance(p, d), Is.EqualTo(.2).Within(1e-12));
            var agents = SameDirectionPair();
            var before = (OrcaAgentInput[])agents.Clone();
            var stamps = new ApplyStamp[2];
            var planned = SolvePair(agents, stamps, 0);
            double wall = (double)agents[1].Position.x + agents[1].Radius;
            Assert.That(ApplyPair(agents, planned, stamps, wall, 0, out _), Is.EqualTo(BatchResult.WallViolation));
            Assert.That(agents, Is.EqualTo(before));
        }

        private static OrcaAgentInput[] SameDirectionPair() => new[]
        {
            Agent(1, float2.zero, new float2(1, 0), new float2(1, 0)),
            Agent(2, new float2(.72f, 0), new float2(.8f, 0), new float2(.8f, 0))
        };

        private static void CheckModifiedBatch(string label, CandidateSource change, BatchResult expected, bool known = true)
        {
            for (int order = 0; order < 3; order++)
            {
                var agents = SameDirectionPair();
                var before = (OrcaAgentInput[])agents.Clone();
                var stamps = new ApplyStamp[2];
                var planned = SolvePair(agents, stamps, order);
                double baseline = CheckPairGeometry(agents, planned, order);
                Assert.That(baseline, Is.GreaterThanOrEqualTo((double)agents[0].Radius + agents[1].Radius - SafetyTolerance));
                var candidates = (Candidate[])planned.Clone();
                double wall = double.PositiveInfinity;
                if (change == CandidateSource.WallRejected)
                {
                    wall = (double)agents[1].Position.x + agents[1].Radius;
                    Assert.That(WallClear(agents[1], planned[1].Displacement, wall), Is.False);
                }
                if (change == CandidateSource.Revoked) stamps[1].Command++;
                if (change == CandidateSource.ChangedOwner) stamps[1].Owner++;
                if (change != CandidateSource.WallRejected)
                    Assert.That(ApplyPair(agents, planned, stamps, wall, order, out _), Is.EqualTo(BatchResult.StaleBatch));
                candidates[1] = new Candidate
                {
                    Known = known, Source = change, Stamp = stamps[1],
                    // An externally supplied step for the controlled owner-change case.
                    // No assumptions about production F2 or Retry are modeled here.
                    Displacement = change == CandidateSource.ChangedOwner && known ? new float2(.025f, 0) : float2.zero
                };
                Assert.That(candidates[0].Displacement, Is.EqualTo(planned[0].Displacement));
                var outcome = ApplyPair(agents, candidates, stamps, wall, order, out double actual);
                Assert.That(outcome, Is.EqualTo(expected));
                if (outcome == BatchResult.Applied)
                {
                    for (int i = 0; i < 2; i++)
                        Assert.That(agents[i].Position, Is.EqualTo(before[i].Position + candidates[i].Displacement));
                }
                else Assert.That(agents, Is.EqualTo(before), "Rejected batch wrote positions or velocities.");
                TestContext.WriteLine(
                    $"{label} order={order} pair={before[0].Id}/{before[1].Id} initial={before[0].Position}/{before[1].Position} " +
                    $"wall={wall:R} planned={planned[0].Displacement}/{planned[1].Displacement} " +
                    $"candidates={candidates[0].Displacement}/{candidates[1].Displacement} source={candidates[1].Source} " +
                    $"plannedMin={baseline:F9} candidateMin={actual:F9} result={outcome} " +
                    $"final={agents[0].Position}/{agents[1].Position} plannedStamp={planned[1].Stamp} currentStamp={stamps[1]}");
            }
        }

        private static Candidate[] SolvePair(OrcaAgentInput[] snapshot, ApplyStamp[] stamps, int order)
        {
            using var owned = new NativeArray<OrcaAgentInput>(1, Allocator.Temp);
            var neighbor = owned;
            using var scratch = new NativeArray<OrcaConstraint>(1, Allocator.Temp);
            var candidates = new Candidate[2];
            var settings = Settings(1);
            settings.Epoch = snapshot[0].Epoch;
            for (int slot = 0; slot < 2; slot++)
            {
                int i = PairIndex(slot, order);
                neighbor[0] = snapshot[1 - i];
                var solved = OrcaSolver.Solve(snapshot[i], neighbor.AsReadOnly(), settings, scratch);
                CheckReference(snapshot[i], solved, scratch);
                candidates[i] = new Candidate
                {
                    Known = true, Source = CandidateSource.Orca, Stamp = stamps[i], Displacement = solved.Velocity * Dt
                };
            }
            return candidates;
        }

        private static BatchResult ApplyPair(OrcaAgentInput[] agents, Candidate[] candidates, ApplyStamp[] current,
            double wall, int order, out double minimum)
        {
            minimum = double.NaN;
            for (int slot = 0; slot < 2; slot++)
            {
                int i = PairIndex(slot, order);
                if (!candidates[i].Stamp.Matches(current[i])) return BatchResult.StaleBatch;
                if (!candidates[i].Known) return BatchResult.UnknownOwner;
                if (!WallClear(agents[i], candidates[i].Displacement, wall)) return BatchResult.WallViolation;
            }
            minimum = CheckPairGeometry(agents, candidates, order);
            if (minimum + SafetyTolerance < (double)agents[0].Radius + agents[1].Radius)
                return BatchResult.UnsafeBatch;

            // No writer is reached until every part of the batch passes.
            for (int slot = 0; slot < 2; slot++)
            {
                int i = PairIndex(slot, order);
                agents[i].Position += candidates[i].Displacement;
                agents[i].Velocity = candidates[i].Displacement / Dt;
            }
            return BatchResult.Applied;
        }

        private static bool WallClear(OrcaAgentInput agent, float2 displacement, double wall)
        {
            float2 end = agent.Position + displacement;
            return math.all(math.isfinite(end)) &&
                math.max((double)agent.Position.x, end.x) + agent.Radius <= wall + SafetyTolerance;
        }

        private static double CheckPairGeometry(OrcaAgentInput[] agents, Candidate[] candidates, int order)
        {
            int a = PairIndex(0, order);
            int b = 1 - a;
            double2 p = (double2)agents[b].Position - agents[a].Position;
            // Assess actual rounded candidate endpoints to match Apply's float position writes.
            double2 end = (double2)(agents[b].Position + candidates[b].Displacement) -
                (agents[a].Position + candidates[a].Displacement);
            double2 d = end - p;
            double result = CandidateMinDistance(p, d);
            Assert.That(result, Is.EqualTo(ReferenceMinDistance(p, d)).Within(1e-10));
            return result;
        }

        // For two entries a fixed seeded permutation only has two possible orders.
        private static int PairIndex(int slot, int order) => order == 0 ? slot : 1 - slot;

        private static double CandidateMinDistance(double2 p, double2 d)
        {
            double square = math.lengthsq(d);
            double t = square == 0 ? 0 : math.clamp(-math.dot(p, d) / square, 0, 1);
            return math.length(p + t * d);
        }

        // Independent convex scalar minimization with explicit endpoint checks.
        private static double ReferenceMinDistance(double2 p, double2 d)
        {
            double left = 0;
            double right = 1;
            for (int iteration = 0; iteration < 96; iteration++)
            {
                double third = (right - left) / 3;
                double a = left + third;
                double b = right - third;
                if (math.lengthsq(p + a * d) < math.lengthsq(p + b * d)) right = b;
                else left = a;
            }
            return math.min(math.length(p + .5 * (left + right) * d), math.min(math.length(p), math.length(p + d)));
        }
    }
}
