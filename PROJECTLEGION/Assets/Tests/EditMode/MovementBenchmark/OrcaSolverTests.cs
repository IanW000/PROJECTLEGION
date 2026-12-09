using System;
using NUnit.Framework;
using ProjectLegion.Benchmarks.Orca;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectLegion.MovementBenchmark.Tests
{
    public sealed partial class OrcaSolverTests
    {
        private const float Dt = 1f / 30f;
        private const double SafetyTolerance = 2e-5;

        private static OrcaAgentInput Agent(ulong id, float2 position, float2 velocity, float2 preferred,
            float radius = .35f, float speed = 1, OrcaMovement movement = OrcaMovement.Cooperative) =>
            new OrcaAgentInput { Id = id, Position = position, Velocity = velocity, PreferredVelocity = preferred,
                Radius = radius, MaxSpeed = speed, Movement = movement };

        private static OrcaSolveSettings Settings(int capacity) => new OrcaSolveSettings
        {
            CompleteNeighborhood = true, ConstraintBudget = capacity, TimeHorizon = 2, DeltaTime = Dt
        };

        [Test]
        [Category("OrcaMathematics")]
        public void PrimitiveContinuousSweepIncludesInteriorTangencyAndZeroVelocity()
        {
            Assert.That(OrcaSolver.MinimumSeparationSquared(new double2(2, 1), new double2(4, 0), 1), Is.EqualTo(1));
            Assert.That(OrcaSolver.MinimumSeparationSquared(new double2(2, 1), new double2(4, 0), .25), Is.EqualTo(2));
            Assert.That(OrcaSolver.MinimumSeparationSquared(new double2(2, 1), double2.zero, 1), Is.EqualTo(5));
        }

        [Test]
        [Category("OrcaMathematics")]
        public void PrimitiveCapAndLegHaveCorrectOrientationAndResponsibility()
        {
            var agent = Agent(1, float2.zero, float2.zero, new float2(1, 0));
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(1, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(1, Allocator.Temp);
            neighbors[0] = Agent(2, new float2(2, 0), float2.zero, float2.zero, movement: OrcaMovement.Locked);
            var result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch);
            Assert.That(scratch[0].Normal.x, Is.EqualTo(-1));
            Assert.That(result.Velocity.x, Is.EqualTo(.65).Within(1e-6));
            CheckReference(agent, result, scratch);
            agent.Velocity = new float2(1, 0);
            neighbors[0] = Agent(2, new float2(2, 0), new float2(-1, 0), new float2(-1, 0));
            var reverse = neighbors[0];
            result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch);
            var normal = scratch[0].Normal;
            CheckReference(agent, result, scratch);
            Assert.That(math.abs(normal.y), Is.GreaterThan(.9));
            neighbors[0] = agent;
            var mirrored = OrcaSolver.Solve(reverse, neighbors.AsReadOnly(), Settings(1), scratch);
            Assert.That(math.length(normal + scratch[0].Normal), Is.LessThan(1e-10));
            Assert.That(math.length(result.Velocity + mirrored.Velocity), Is.LessThan(1e-6));
        }

        [Test]
        [Category("OrcaMathematics")]
        public void PrimitiveNearTangentAndParallelAtSupportedCoordinateBoundary()
        {
            var agent = Agent(1, new float2(9998, 9998), new float2(1, 0), new float2(1, 0));
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(3, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(3, Allocator.Temp);
            neighbors[0] = Agent(2, agent.Position + new float2(1, .7f), float2.zero, float2.zero,
                movement: OrcaMovement.Locked);
            neighbors[1] = Agent(3, agent.Position + new float2(1, .701f), float2.zero, float2.zero,
                movement: OrcaMovement.Locked);
            neighbors[2] = Agent(4, agent.Position + new float2(1, .7f), float2.zero, float2.zero,
                movement: OrcaMovement.Locked);
            var result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(3), scratch);
            Assert.That(result.Status, Is.EqualTo(OrcaSolveStatus.Solved));
            CheckReference(agent, result, scratch);
        }

        [Test]
        [Category("OrcaMathematics")]
        public void BasicT1SpeedDiskAndZeroPreference()
        {
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(0, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(0, Allocator.Temp);
            var agent = Agent(1, float2.zero, float2.zero, new float2(3, 4));
            var result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(0), scratch);
            Assert.That(result.Velocity.x, Is.EqualTo(.6).Within(1e-6));
            Assert.That(result.Velocity.y, Is.EqualTo(.8).Within(1e-6));
            CheckReference(agent, result, scratch);
            agent.PreferredVelocity = float2.zero;
            Assert.That(OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(0), scratch).Velocity, Is.EqualTo(float2.zero));
            agent.MaxSpeed = 0;
            agent.PreferredVelocity = new float2(1, 0);
            CheckReference(agent, OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(0), scratch), scratch);
        }

        [TestCase(-.1f)]
        [TestCase(0f)]
        [Category("OrcaMathematics")]
        public void BasicT7OverlapAndCoincidence(float offset)
        {
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(1, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(1, Allocator.Temp);
            neighbors[0] = Agent(2, new float2(offset, 0), float2.zero, float2.zero);
            var agent = Agent(1, float2.zero, float2.zero, new float2(1, 0));
            var result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch);
            Assert.That(result.Status, Is.EqualTo(OrcaSolveStatus.InitialOverlap));
            Assert.That(result.BlockingNeighbor, Is.EqualTo(2));
            Assert.That(result.Velocity, Is.EqualTo(float2.zero));
        }

        [Test]
        [Category("OrcaMathematics")]
        public void PrimitiveEpochFiniteAndCapacityGuards()
        {
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(1, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(0, Allocator.Temp);
            var agent = Agent(1, float2.zero, float2.zero, float2.zero);
            neighbors[0] = Agent(2, new float2(2, 0), float2.zero, float2.zero);
            Assert.That(OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(0), scratch).Status,
                Is.EqualTo(OrcaSolveStatus.IncompleteNeighborhood));
            Assert.That(OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch).Status,
                Is.EqualTo(OrcaSolveStatus.ScratchCapacityExceeded));
            var settings = Settings(1);
            settings.CompleteNeighborhood = false;
            Assert.That(OrcaSolver.Solve(agent, neighbors.AsReadOnly(), settings, scratch).Status,
                Is.EqualTo(OrcaSolveStatus.IncompleteNeighborhood));
            settings = Settings(1);
            settings.Epoch = 2;
            Assert.That(OrcaSolver.Solve(agent, neighbors.AsReadOnly(), settings, scratch).Status,
                Is.EqualTo(OrcaSolveStatus.InvalidInput));
            agent.Position.x = float.PositiveInfinity;
            Assert.That(OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch).Status,
                Is.EqualTo(OrcaSolveStatus.InvalidInput));
        }

        [TestCase(2)]
        [TestCase(3)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(8)]
        [Category("OrcaMathematics")]
        public void BasicPairsPassSafely(int scenario)
        {
            var left = Agent(1, new float2(-1.5f, 0), new float2(1, 0), new float2(1, 0));
            var right = Agent(2, new float2(1.5f, 0), new float2(-1, 0), new float2(-1, 0));
            if (scenario == 3)
                right = Agent(2, new float2(0, -1.5f), new float2(0, 1), new float2(0, 1));
            if (scenario is 5 or 6)
                right = Agent(2, float2.zero, float2.zero, float2.zero, movement: OrcaMovement.Locked);
            if (scenario == 6)
                left = Agent(1, new float2(-1, 0), float2.zero, float2.zero, movement: OrcaMovement.Locked);
            if (scenario == 8)
                right = Agent(2, new float2(1.5f, .12f), new float2(-.65f, 0), new float2(-.65f, 0), .45f, .65f);
            Simulate($"T{scenario}", new[] { left, right }, 180, scenario is 2 or 3 or 5 or 8 ? 2.5f : 0);
        }

        [TestCase(0f)]
        [TestCase(.14f)]
        [Category("OrcaMathematics")]
        public void GroupT4MirroredAndAsymmetric(float offset)
        {
            var agents = new OrcaAgentInput[6];
            for (int i = 0; i < 3; i++)
            {
                agents[i] = Agent((ulong)i + 1, new float2(-1.75f, (i - 1) * .9f), new float2(1, 0), new float2(1, 0));
                agents[i + 3] = Agent((ulong)i + 4, new float2(1.75f, (i - 1) * .9f + offset),
                    new float2(-1, 0), new float2(-1, 0));
            }
            Simulate($"T4/{offset}", agents, 180, 0);
        }

        [Test]
        [Category("OrcaMathematics")]
        public void GroupT9StaticWallIsCheckedBySeparateOracle()
        {
            var agents = new[] { Agent(1, new float2(-1.5f, -.15f), new float2(1, 0), new float2(1, 0)),
                Agent(2, new float2(1.5f, .15f), new float2(-1, 0), new float2(-1, 0)) };
            Simulate("T9 corridor", agents, 180, 2.5f, 1.25f);
            var throughWall = Agent(1, new float2(0, .85f), float2.zero, new float2(0, 1));
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(0, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(0, Allocator.Temp);
            var result = OrcaSolver.Solve(throughWall, neighbors.AsReadOnly(), Settings(0), scratch);
            Assert.That(result.Status, Is.EqualTo(OrcaSolveStatus.Solved));
            Assert.That(WallViolation(throughWall.Position, throughWall.Position + result.Velocity * Dt,
                throughWall.Radius, 1.2f), Is.True);
        }

        [Test]
        [Category("OrcaMathematics")]
        public void GroupT10InfeasibleIsNotAnImplicitSafeStop()
        {
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(2, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(2, Allocator.Temp);
            var agent = Agent(1, float2.zero, float2.zero, float2.zero, speed: 0);
            neighbors[0] = Agent(2, new float2(1, 0), new float2(-1, 0), new float2(-1, 0));
            neighbors[1] = Agent(3, new float2(-1, 0), new float2(1, 0), new float2(1, 0));
            var result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(2), scratch);
            Assert.That(result.Status, Is.EqualTo(OrcaSolveStatus.Infeasible));
            Assert.That(result.MaxResidual, Is.GreaterThan(0));
            CheckReference(agent, result, scratch);
            Assert.That(OrcaSolver.MinimumSeparationSquared(new double2(1, 0), new double2(1, 0), 1), Is.Zero);
            Assert.That(OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch).Status,
                Is.EqualTo(OrcaSolveStatus.IncompleteNeighborhood));
        }

        [Test]
        [Category("OrcaMathematics")]
        public void PrimitiveReferenceAndNeighborPermutations()
        {
            var agent = Agent(1, float2.zero, new float2(.5f, .1f), new float2(.7f, .4f));
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(4, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(4, Allocator.Temp);
            OrcaSolveResult baseline = default;
            int[][] orders = { new[] { 0, 1, 2, 3 }, new[] { 3, 2, 1, 0 }, new[] { 1, 3, 0, 2 }, new[] { 0, 1, 2, 3 } };
            for (int run = 0; run < orders.Length; run++)
            {
                for (int i = 0; i < neighbors.Length; i++)
                {
                    int next = orders[run][i];
                    float angle = 1.45f * next;
                    neighbors[i] = Agent((ulong)next + 2, 1.4f * new float2(math.cos(angle), math.sin(angle)),
                        float2.zero, float2.zero, movement: OrcaMovement.Locked);
                }
                var result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(4), scratch);
                CheckReference(agent, result, scratch);
                if (run == 0) baseline = result;
                Assert.That(result.Status, Is.EqualTo(baseline.Status));
                Assert.That(math.distance(result.Velocity, baseline.Velocity), Is.LessThan(1e-7));
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct SolveJob : IJob
        {
            public OrcaAgentInput Agent;
            [ReadOnly] public NativeArray<OrcaAgentInput> Neighbors;
            public NativeArray<OrcaConstraint> Scratch;
            public NativeArray<OrcaSolveResult> Output;
            public NativeArray<int> ManagedMarker;

            public void Execute()
            {
                int managed = 0;
                MarkManaged(ref managed);
                ManagedMarker[0] = managed;
                Output[0] = OrcaSolver.Solve(Agent, Neighbors.AsReadOnly(), Settings(Neighbors.Length), Scratch);
            }

            [BurstDiscard]
            private static void MarkManaged(ref int marker) => marker = 1;
        }

        [Test]
        [Category("OrcaMathematics")]
        public void PrimitiveBurstJobMatchesReferenceAndActuallyRunsNative()
        {
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(1, Allocator.TempJob);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(1, Allocator.TempJob);
            using var output = new NativeArray<OrcaSolveResult>(1, Allocator.TempJob);
            using var marker = new NativeArray<int>(1, Allocator.TempJob);
            var agent = Agent(1, float2.zero, new float2(1, 0), new float2(1, 0));
            neighbors[0] = Agent(2, new float2(2, 0), new float2(-1, 0), new float2(-1, 0));
            new SolveJob { Agent = agent, Neighbors = neighbors, Scratch = scratch, Output = output,
                ManagedMarker = marker }.Schedule().Complete();
            Assert.That(marker[0], Is.Zero, "The job ran through managed fallback.");
            Assert.That(output[0].Status, Is.EqualTo(OrcaSolveStatus.Solved));
            CheckReference(agent, output[0], scratch);
            long allocations = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocations;
            Assert.That(allocated, Is.Zero);
            TestContext.WriteLine($"Scratch={UnsafeUtility.SizeOf<OrcaConstraint>()} bytes per constraint; managed hot loop={allocated} bytes");
        }

        private static bool WallViolation(float2 a, float2 b, float radius, float halfWidth) =>
            math.max(math.abs(a.y), math.abs(b.y)) + radius > halfWidth + SafetyTolerance;

        // Explicit cases keep their original passage assertions and can run via OrcaHistoricalProgress.
        [TestCase(1, Category = "OrcaHistoricalProgress", Explicit = true)]
        [TestCase(2, Category = "OrcaMathematics")]
        [TestCase(3, Category = "OrcaHistoricalProgress", Explicit = true)]
        [TestCase(4, Category = "OrcaMathematics")]
        [TestCase(5, Category = "OrcaMathematics")]
        public void StaticStartAndCommandChange(int scenario)
        {
            var left = Agent(1, new float2(-1.5f, 0), float2.zero, new float2(1, 0));
            var right = Agent(2, new float2(1.5f, 0), float2.zero, new float2(-1, 0));
            if (scenario == 2)
                right = Agent(2, new float2(0, -1.5f), float2.zero, new float2(0, 1));
            if (scenario == 3)
                right = Agent(2, float2.zero, float2.zero, float2.zero, movement: OrcaMovement.Locked);
            if (scenario == 5)
                right.Position.y = .25f;
            var agents = new[] { left, right };
            if (scenario == 4)
            {
                agents = new OrcaAgentInput[6];
                for (int i = 0; i < 3; i++)
                {
                    agents[i] = Agent((ulong)i + 1, new float2(-1.75f, (i - 1) * .9f), float2.zero, new float2(1, 0));
                    agents[i + 3] = Agent((ulong)i + 4, new float2(1.75f, (i - 1) * .9f + .14f),
                        float2.zero, new float2(-1, 0));
                }
            }
            Simulate($"S{scenario}", agents, 180, 2.5f, auditOrders: true,
                mirrorPair: scenario == 1, changeAt: scenario == 5 ? 15 : -1);
        }

        [TestCase(.69999f, OrcaSolveStatus.InitialOverlap)]
        [TestCase(.7f, OrcaSolveStatus.Solved)]
        [TestCase(.70001f, OrcaSolveStatus.Solved)]
        [Category("OrcaMathematics")]
        public void StaticStartContactBoundary(float separation, OrcaSolveStatus expected)
        {
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(1, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(1, Allocator.Temp);
            var agent = Agent(1, float2.zero, float2.zero, new float2(1, 0));
            neighbors[0] = Agent(2, new float2(separation, 0), float2.zero, float2.zero, movement: OrcaMovement.Locked);
            var result = OrcaSolver.Solve(agent, neighbors.AsReadOnly(), Settings(1), scratch);
            Assert.That(result.Status, Is.EqualTo(expected));
            if (expected == OrcaSolveStatus.Solved) CheckReference(agent, result, scratch);
        }

        private static void Simulate(string label, OrcaAgentInput[] agents, int steps, float requiredProgress,
            float wallHalfWidth = float.PositiveInfinity, bool auditOrders = false, bool mirrorPair = false, int changeAt = -1)
        {
            var initial = (OrcaAgentInput[])agents.Clone();
            var next = new float2[agents.Length];
            var stagnation = new int[agents.Length];
            var previousSide = new int[agents.Length];
            var passed = new int[agents.Length];
            var firstMovement = new int[agents.Length];
            var firstAvoidance = new int[agents.Length];
            Array.Fill(passed, -1);
            Array.Fill(firstMovement, -1);
            Array.Fill(firstAvoidance, -1);
            int lateralChanges = 0, headingReversals = 0, failures = 0, violations = 0, wallViolations = 0, longestStagnation = 0;
            int maxConstraints = 0, initialOverlaps = 0;
            double minimum = double.PositiveInfinity, deviation = 0;
            for (int i = 0; i < agents.Length; i++)
            for (int j = 0; j < i; j++)
                if (math.distance(agents[i].Position, agents[j].Position) < agents[i].Radius + agents[j].Radius) initialOverlaps++;
            using var ownedNeighbors = new NativeArray<OrcaAgentInput>(agents.Length - 1, Allocator.Temp);
            var neighbors = ownedNeighbors;
            using var scratch = new NativeArray<OrcaConstraint>(neighbors.Length, Allocator.Temp);
            for (int step = 0; step < steps; step++)
            {
                var settings = Settings(neighbors.Length);
                settings.Epoch = (ulong)step;
                for (int i = 0; i < agents.Length; i++)
                {
                    agents[i].Epoch = settings.Epoch;
                    agents[i].PreferredVelocity = changeAt >= 0 && step < changeAt
                        ? new float2(0, 1) : initial[i].PreferredVelocity;
                }
                if (step == changeAt)
                    TestContext.WriteLine($"command changed at {step}; actual={agents[0].Velocity}/{agents[1].Velocity}");
                for (int i = 0; i < agents.Length; i++)
                {
                    int n = 0;
                    for (int j = 0; j < agents.Length; j++)
                        if (i != j) neighbors[n++] = agents[j];
                    var result = OrcaSolver.Solve(agents[i], neighbors.AsReadOnly(), settings, scratch);
                    maxConstraints = math.max(maxConstraints, result.ConstraintCount);
                    bool solved = result.Status == OrcaSolveStatus.Solved;
                    if (solved) CheckReference(agents[i], result, scratch);
                    else if (result.Status != OrcaSolveStatus.Locked) failures++;
                    if (auditOrders)
                    {
                        for (int order = 0; order < 3; order++)
                        {
                            for (int k = 0; k < neighbors.Length; k++)
                            {
                                int slot = order == 0 ? neighbors.Length - k - 1 :
                                    order == 1 ? (k + 2) % neighbors.Length : k;
                                neighbors[k] = agents[slot < i ? slot : slot + 1];
                            }
                            var repeated = OrcaSolver.Solve(agents[i], neighbors.AsReadOnly(), settings, scratch);
                            Assert.That(repeated.Status, Is.EqualTo(result.Status));
                            Assert.That(math.distance(repeated.Velocity, result.Velocity), Is.LessThan(1e-7));
                        }
                    }
                    next[i] = result.Velocity;
                    var preference = agents[i].PreferredVelocity;
                    if (firstMovement[i] < 0 && math.lengthsq(next[i]) > 1e-8f) firstMovement[i] = step;
                    if (firstAvoidance[i] < 0 && math.distance(preference, next[i]) > 1e-4f) firstAvoidance[i] = step;
                    deviation += math.distance(preference, next[i]);
                    float lateral = preference.x * next[i].y - preference.y * next[i].x;
                    int side = math.abs(lateral) < .01f ? 0 : math.sign(lateral) > 0 ? 1 : -1;
                    if (side != 0)
                    {
                        if (previousSide[i] != 0 && previousSide[i] != side) lateralChanges++;
                        previousSide[i] = side;
                    }
                    if (math.dot(agents[i].Velocity, next[i]) < -.001f) headingReversals++;
                    bool moving = agents[i].Movement != OrcaMovement.Locked;
                    stagnation[i] = moving && math.dot(preference, next[i]) < .01f ? stagnation[i] + 1 : 0;
                    longestStagnation = math.max(longestStagnation, stagnation[i]);
                }
                if (mirrorPair) Assert.That(math.length(next[0] + next[1]), Is.LessThan(1e-7));
                for (int i = 0; i < agents.Length; i++)
                {
                    float2 end = agents[i].Position + Dt * next[i];
                    if (WallViolation(agents[i].Position, end, agents[i].Radius, wallHalfWidth)) wallViolations++;
                    for (int j = 0; j < i; j++)
                    {
                        double2 p = (double2)agents[i].Position - agents[j].Position;
                        // Sweep actual rounded endpoints, independent of the solver predictor.
                        float2 otherEnd = agents[j].Position + Dt * next[j];
                        double2 stepDifference = (double2)end - otherEnd - p;
                        double square = math.lengthsq(stepDifference);
                        double fraction = square == 0 ? 0 : math.clamp(-math.dot(p, stepDifference) / square, 0, 1);
                        double separation = math.length(p + fraction * stepDifference);
                        minimum = math.min(minimum, separation);
                        if (separation + SafetyTolerance < (double)agents[i].Radius + agents[j].Radius) violations++;
                    }
                }
                for (int i = 0; i < agents.Length; i++)
                {
                    agents[i].Velocity = next[i];
                    agents[i].Position += Dt * next[i];
                    if (passed[i] < 0 && math.dot(agents[i].Position - initial[i].Position,
                        math.normalizesafe(initial[i].PreferredVelocity)) >= 2.5f) passed[i] = step + 1;
                }
            }

            TestContext.WriteLine($"{label} N={agents.Length} steps={steps} min={minimum:F8} initialOverlap={initialOverlaps} " +
                $"violations={violations} wall={wallViolations} meanDeviation={deviation / (agents.Length * steps):F5} " +
                $"stagnation={longestStagnation} lateral={lateralChanges} reversals={headingReversals} failures={failures} " +
                $"neighbors={neighbors.Length} constraints={maxConstraints} scratch={scratch.Length * UnsafeUtility.SizeOf<OrcaConstraint>()}");
            for (int i = 0; i < agents.Length; i++)
            {
                float progress = math.dot(agents[i].Position - initial[i].Position, math.normalizesafe(initial[i].PreferredVelocity));
                TestContext.WriteLine($"id={agents[i].Id} {initial[i].Position}->{agents[i].Position} progress={progress:F5} " +
                    $"passStep={passed[i]} firstMovement={firstMovement[i]} firstAvoidance={firstAvoidance[i]}");
            }
            Assert.That(failures, Is.Zero);
            Assert.That(violations, Is.Zero);
            Assert.That(wallViolations, Is.Zero);
            for (int i = 0; i < agents.Length; i++)
            {
                float progress = math.dot(agents[i].Position - initial[i].Position, math.normalizesafe(initial[i].PreferredVelocity));
                if (agents[i].Movement == OrcaMovement.Locked)
                    Assert.That(agents[i].Position, Is.EqualTo(initial[i].Position));
                else
                    Assert.That(progress, Is.GreaterThanOrEqualTo(requiredProgress));
            }
        }

        // Enumerate candidates of the convex disk/half-plane intersection independently
        // of the solver's incremental active-boundary method. All calculations use double.
        private static void CheckReference(OrcaAgentInput agent, OrcaSolveResult result, NativeArray<OrcaConstraint> constraints)
        {
            double2 preferred = agent.PreferredVelocity;
            double speed = agent.MaxSpeed;
            double best = double.PositiveInfinity;
            Consider(preferred, preferred, speed, constraints, ref best);
            double length = math.length(preferred);
            if (length != 0) Consider(preferred * (speed / length), preferred, speed, constraints, ref best);
            Consider(double2.zero, preferred, speed, constraints, ref best);
            for (int i = 0; i < constraints.Length; i++)
            {
                var c = constraints[i];
                double offset = math.dot(c.Normal, c.Point);
                var normal = c.Normal;
                var tangent = new double2(-normal.y, normal.x);
                Consider(preferred + (offset - math.dot(preferred, normal)) * normal, preferred, speed, constraints, ref best);
                double remaining = speed * speed - offset * offset;
                if (remaining >= 0)
                {
                    Consider(offset * normal + math.sqrt(remaining) * tangent, preferred, speed, constraints, ref best);
                    Consider(offset * normal - math.sqrt(remaining) * tangent, preferred, speed, constraints, ref best);
                }
                for (int j = 0; j < i; j++)
                {
                    var other = constraints[j];
                    double determinant = normal.x * other.Normal.y - normal.y * other.Normal.x;
                    if (determinant == 0) continue;
                    double offset2 = math.dot(other.Normal, other.Point);
                    Consider(new double2(offset * other.Normal.y - normal.y * offset2,
                        normal.x * offset2 - offset * other.Normal.x) / determinant, preferred, speed, constraints, ref best);
                }
            }
            if (result.Status == OrcaSolveStatus.Infeasible)
            {
                Assert.That(double.IsPositiveInfinity(best), Is.True, "Reference found a feasible velocity.");
                return;
            }
            Assert.That(result.Status, Is.EqualTo(OrcaSolveStatus.Solved));
            Assert.That(best, Is.LessThan(double.PositiveInfinity));
            double observed = double.PositiveInfinity;
            Consider(result.Velocity, preferred, speed, constraints, ref observed, OrcaSolver.VelocityTolerance(agent.MaxSpeed));
            Assert.That(observed, Is.EqualTo(best).Within(2e-6 * math.max(1d, math.length(preferred) + speed)));
        }

        private static void Consider(double2 candidate, double2 preferred, double speed, NativeArray<OrcaConstraint> constraints,
            ref double best, double tolerance = 1e-9)
        {
            if (!math.all(math.isfinite(candidate)) || math.length(candidate) > speed + tolerance) return;
            for (int i = 0; i < constraints.Length; i++)
            {
                var c = constraints[i];
                if (math.dot(candidate - c.Point, c.Normal) < -tolerance) return;
            }
            best = math.min(best, math.length(candidate - preferred));
        }
    }
}
