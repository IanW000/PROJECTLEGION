#if UNITY_EDITOR
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay.Tests
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(UnitOverlapResolutionSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    internal partial class ExperimentalPairPostOverlapObserver : SystemBase
    {
        private UnitMovementSystem _movement;

        protected override void OnCreate() => _movement = World.GetExistingSystemManaged<UnitMovementSystem>();

        protected override void OnUpdate() =>
            Dependency = _movement.ScheduleExperimentalOverlapObservation(GetComponentLookup<LocalTransform>(true), Dependency);

        internal UnitMovementSystem.PairObservation ReadForTest()
        {
            Dependency.Complete();
            return _movement.ExperimentalPairObservation;
        }
    }

    public sealed partial class RtsUnitNavigationTests
    {
        [TestCase("N1-exact", true)]
        [TestCase("N2-rounding", true)]
        [TestCase("N3-overspeed", false)]
        [TestCase("N4-external-ulp", false)]
        [TestCase("N7-zero-dt", false)]
        [TestCase("N7-nonfinite-dt", false)]
        [TestCase("N10-unreplayable", false)]
        public void ExperimentalOrcaPairC13SpeedBoundary(string variant, bool expected)
        {
            float dt = 1f / 30;
            float speed = variant == "N1-exact" ? .9375f : 1f;
            float2 start = new float2(8, 4);
            var step = new float2((variant == "N3-overspeed" ? 1.02f : speed) * dt, 0);
            float2 endpoint = start + step;
            if (variant == "N10-unreplayable") endpoint.x = math.asfloat(math.asint(endpoint.x) + 1);
            float2 current = endpoint;
            if (variant == "N4-external-ulp") current.x = math.asfloat(math.asint(current.x) + 1);
            if (variant == "N7-zero-dt") dt = 0;
            if (variant == "N7-nonfinite-dt") dt = float.NaN;
            bool accepted = UnitMovementSystem.TryExperimentalPredictionVelocity(start, endpoint, current, step, dt, speed,
                out var observed, out var prediction, out var source);
            Assert.That(accepted, Is.EqualTo(expected));
            Assert.That(source, Is.EqualTo(variant switch
            {
                "N1-exact" => UnitMovementSystem.PairVelocitySource.Observed,
                "N2-rounding" => UnitMovementSystem.PairVelocitySource.ObservedRoundedAtSpeedLimit,
                _ => UnitMovementSystem.PairVelocitySource.Unavailable
            }));
            if (expected) Assert.That(prediction.x, Is.EqualTo(speed).Within(2e-7f));
            else Assert.That(prediction, Is.EqualTo(float2.zero));
            if (variant == "N2-rounding") Assert.That(observed.x, Is.GreaterThan(speed + 2e-7f));
            TestContext.WriteLine($"{variant} accepted={accepted} dt={dt:R} max={speed:R} step={step} " +
                $"replay={start + step} endpoint={endpoint} current={current} observed={observed} prediction={prediction} source={source}");
        }

        [Test]
        public void ExperimentalOrcaPairC13RepeatedLegalStepsAtIncreasingMagnitude()
        {
            const float dt = 1f / 30;
            var position = new float2(1, 3);
            var step = new float2(dt, 0);
            int rounded = 0;
            for (int i = 0; i < 2048; i++)
            {
                var endpoint = position + step;
                Assert.That(UnitMovementSystem.TryExperimentalPredictionVelocity(position, endpoint, endpoint, step,
                    dt, 1, out _, out var prediction, out var source), Is.True);
                Assert.That(prediction.x, Is.LessThanOrEqualTo(1 + 2e-7f));
                if (source == UnitMovementSystem.PairVelocitySource.ObservedRoundedAtSpeedLimit) rounded++;
                position = endpoint;
            }
            Assert.That(rounded, Is.GreaterThan(0));
            TestContext.WriteLine($"N8 ticks=2048 rounded={rounded} final={position}");
        }

        [TestCase("normal")]
        [TestCase("one")]
        [TestCase("both")]
        [TestCase("external")]
        [TestCase("stale")]
        public void ExperimentalOrcaPairC12History(string variant)
        {
            using var rig = NewPairWorld(false, out var movement);
            bool overlap = variant is "one" or "both";
            Entity a = AddCommanded(rig, new float2(4, 5.5f), new float2(14, 5.5f));
            Entity b = AddCommanded(rig, new float2(overlap ? 4.6f : 6, 5.5f), new float2(8, 5.5f));
            if (variant == "one") rig.Manager.RemoveComponent<UnitOverlapCorrection>(b);
            var units = new[] { a, b };
            var pre = AddPairObserver(rig, units);
            var post = AddPostOverlapObserver(rig);
            movement.ConfigureExperimentalPair(a, b, new float2(1, 0), new float2(1, 0), true,
                allowLegacyFallback: false, observeOverlap: true);
            rig.Step(units);
            var first = post.ReadForTest();
            Assert.That(first.ObservedEpoch, Is.EqualTo(first.Epoch));
            Assert.That(first.PostApplyA, Is.EqualTo(pre.Positions[0]));
            Assert.That(first.PostOverlapA, Is.EqualTo(rig.Position(a)));
            Assert.That(math.any(first.CorrectionA != float2.zero), Is.EqualTo(overlap));
            Assert.That(math.any(first.CorrectionB != float2.zero), Is.EqualTo(variant == "both"));
            LogHistory(variant, first);
            if (variant == "external")
            {
                var transform = rig.Manager.GetComponentData<LocalTransform>(a);
                transform.Position.z += .125f;
                rig.Manager.SetComponentData(a, transform);
            }
            if (variant == "stale")
            {
                post.Enabled = false;
                rig.Step(units);
                post.Enabled = true;
            }
            rig.Step(units);
            var next = post.ReadForTest();
            var expected = variant switch
            {
                "one" or "both" => UnitMovementSystem.PairOutcome.KnownCorrectedHistory,
                "external" => UnitMovementSystem.PairOutcome.ExternalDiscontinuity,
                "stale" => UnitMovementSystem.PairOutcome.StaleObservation,
                _ => UnitMovementSystem.PairOutcome.Applied
            };
            Assert.That(next.Outcome, Is.EqualTo(expected));
            if (variant != "normal")
            {
                Assert.That(next.AppliedA, Is.EqualTo(float2.zero));
                Assert.That(next.AppliedB, Is.EqualTo(float2.zero));
            }
            else
            {
                Assert.That(next.VelocitySourceA, Is.Not.EqualTo(UnitMovementSystem.PairVelocitySource.Seed));
                Assert.That(next.ObservedA, Is.EqualTo(first.NetVelocityA));
            }
            LogHistory(variant, next);
            if (variant == "both")
            {
                Assert.That(math.any(next.CorrectionA != float2.zero), Is.True);
                rig.Step(units);
                var third = post.ReadForTest();
                Assert.That(third.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.KnownCorrectedHistory));
                Assert.That(third.AppliedA, Is.EqualTo(float2.zero));
                Assert.That(third.AppliedB, Is.EqualTo(float2.zero));
                LogHistory(variant, third);
            }
        }

        private static void LogHistory(string variant, UnitMovementSystem.PairObservation o) =>
            TestContext.WriteLine($"history={variant} epoch={o.Epoch}/{o.ObservedEpoch} outcome={o.Outcome} " +
                $"start={o.StartA}/{o.StartB} postApply={o.PostApplyA}/{o.PostApplyB} postOverlap={o.PostOverlapA}/{o.PostOverlapB} " +
                $"appliedVelocity={o.ApplyVelocityA}/{o.ApplyVelocityB} corrected={o.CorrectionA}/{o.CorrectionB} " +
                $"netVelocity={o.NetVelocityA}/{o.NetVelocityB} prediction={o.VelocityA}/{o.VelocityB} source={o.VelocitySourceA}/{o.VelocitySourceB}");

        private static ExperimentalPairPostOverlapObserver AddPostOverlapObserver(Simulation rig)
        {
            var observer = rig.TestWorld.CreateSystemManaged<ExperimentalPairPostOverlapObserver>();
            var group = rig.TestWorld.GetExistingSystemManaged<SimulationSystemGroup>();
            group.AddSystemToUpdateList(observer);
            group.SortSystems();
            return observer;
        }

        [TestCase(false, .719666680)]
        [TestCase(true, .689833364)]
        public void ExperimentalOrcaPairC12SharedValidatorMatchesB4(bool frontStops, double expected)
        {
            float2 a = float2.zero;
            float2 b = new float2(.72f, 0);
            float2 endA = a + new float2(.03016667f, 0);
            float2 endB = b + new float2(frontStops ? 0 : .02983334f, 0);
            bool safe = UnitMovementSystem.ValidateExperimentalPairSeparation(a, b, endA, endB, .7f, out double measured);
            Assert.That(safe, Is.EqualTo(!frontStops));
            Assert.That(measured, Is.EqualTo(expected).Within(1e-7));
            // Independent reference for this collinear witness: positive relative X strictly
            // decreases, so the minimum over the entire interval is the final X gap.
            double finalGap = (double)endB.x - endA.x;
            Assert.That(finalGap, Is.InRange(0, (double)b.x - a.x));
            Assert.That(measured, Is.EqualTo(finalGap).Within(1e-12));
            TestContext.WriteLine($"B4 stopped={frontStops} candidate={endA}/{endB} safe={safe} minimum={measured:F9}");
        }

        [Test]
        public void ExperimentalOrcaPairC12RealCollisionCourse()
        {
            // Fixed geometry, bounded schedule perturbation only. Stop on the first completed witness.
            foreach (int gap in new[] { 1, 5, 10 })
                if (RunRealCollisionCourse(gap)) return;
            Assert.Fail("No real A* avoidance and passage witness in the three declared command schedules.");
        }

        private static bool RunRealCollisionCourse(int gap)
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), true, local: true, sortSystems: true);
            rig.ConfigureOccupancyOptions(3, 1f / 30f);
            var manager = rig.Manager;
            var movement = rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>();
            Entity prefab = rig.Add(float2.zero);
            manager.AddComponent<Prefab>(prefab);
            manager.AddComponentData(prefab, new WorldRenderBounds());
            manager.SetComponentData(prefab, new UnitStats { MovementSpeed = .9375f });
            var starts = new[] { new float2(4.5f, 8.5f), new float2(8.5f, 4.5f) };
            foreach (var start in starts)
            {
                var spawner = manager.CreateEntity(typeof(UnitSpawnRequest));
                manager.SetComponentData(spawner, new UnitSpawnRequest
                {
                    Prefab = prefab, Count = 1, Spacing = 1, Origin = new float3(start.x, 0, start.y)
                });
            }
            rig.Step();
            using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<UnitTag>());
            using var spawned = query.ToEntityArray(Allocator.Temp);
            Assert.That(spawned.Length, Is.EqualTo(2));
            var units = rig.Position(spawned[0]).Equals(starts[0]) ?
                new[] { spawned[0], spawned[1] } : new[] { spawned[1], spawned[0] };
            for (int i = 0; i < units.Length; i++)
            {
                Assert.That(rig.Position(units[i]), Is.EqualTo(starts[i]));
                manager.SetComponentData(units[i], new WorldRenderBounds
                {
                    Value = new AABB { Center = new float3(starts[i].x, 0, starts[i].y), Extents = new float3(.25f) }
                });
            }
            var selection = rig.TestWorld.GetOrCreateSystemManaged<UnitSelectionSystem>();
            SelectAt(selection, rig.Position(units[0]), false);
            rig.Command(new float2(13.5f, 8.5f));
            long requestA = 0, requestB = 0;
            for (int i = 0; i < gap; i++)
            {
                rig.Step(units);
                if (rig.State(units[0]).RequestId != 0) requestA = rig.State(units[0]).RequestId;
            }
            SelectAt(selection, rig.Position(units[1]), false);
            rig.Command(new float2(8.5f, 13.5f));
            WaitForFollowing(rig, units, ref requestA, ref requestB);
            Assert.That(requestA, Is.Not.Zero);
            Assert.That(requestB, Is.Not.Zero);
            var navA = rig.State(units[0]);
            var navB = rig.State(units[1]);
            Assert.That(navA.Command, Is.Not.EqualTo(navB.Command));
            float2 seedStartA = rig.Position(units[0]);
            float2 seedStartB = rig.Position(units[1]);
            rig.Step(units);
            var seedA = (rig.Position(units[0]) - seedStartA) / (1f / 30);
            var seedB = (rig.Position(units[1]) - seedStartB) / (1f / 30);
            var post = AddPostOverlapObserver(rig);
            movement.ConfigureExperimentalPair(units[0], units[1], seedA, seedB, true,
                allowLegacyFallback: false, observeOverlap: true);
            TestContext.WriteLine($"course gap={gap} units={units[0]}/{units[1]} " +
                $"ids={manager.GetComponentData<UnitId>(units[0]).Value}/{manager.GetComponentData<UnitId>(units[1]).Value} " +
                $"initial={starts[0]}/{starts[1]} commands={navA.Command}/{navB.Command} targets={navA.TargetVersion}/{navB.TargetVersion} " +
                $"requests={requestA}/{requestB} slots={navA.Slot}:{navA.SlotVersion}/{navB.Slot}:{navB.SlotVersion} " +
                $"original={manager.GetComponentData<UnitArrivalState>(units[0]).OriginalSlot}/{manager.GetComponentData<UnitArrivalState>(units[1]).OriginalSlot} " +
                $"seed={seedA}/{seedB}");
            int conflicts = 0, avoided = 0, applied = 0, clipped = 0, rounded = 0;
            double minApply = double.PositiveInfinity, minOverlap = double.PositiveInfinity;
            var outcomes = new System.Collections.Generic.Dictionary<UnitMovementSystem.PairOutcome, int>();
            UnitMovementSystem.PairObservation previous = default;
            for (int tick = 0; tick < 250; tick++)
            {
                var startA = rig.Position(units[0]);
                var startB = rig.Position(units[1]);
                rig.Step(units);
                var o = post.ReadForTest();
                outcomes.TryGetValue(o.Outcome, out int count);
                outcomes[o.Outcome] = count + 1;
                var nA = rig.State(units[0]);
                var nB = rig.State(units[1]);
                bool crossing = rig.Position(units[0]).x >= 9.5f && rig.Position(units[1]).y >= 9.5f;
                Assert.That(o.ObservedEpoch, Is.EqualTo(o.Epoch));
                Assert.That(o.PostOverlapA, Is.EqualTo(rig.Position(units[0])));
                Assert.That(o.PostOverlapB, Is.EqualTo(rig.Position(units[1])));
                minApply = math.min(minApply, PairDistance(startA, startB, o.PostApplyA, o.PostApplyB));
                minOverlap = math.min(minOverlap, PairDistance(o.PostApplyA, o.PostApplyB, o.PostOverlapA, o.PostOverlapB));
                Assert.That(math.min(minApply, minOverlap), Is.GreaterThanOrEqualTo(.69998));
                if (o.Outcome == UnitMovementSystem.PairOutcome.Applied)
                {
                    applied++;
                    if (o.VelocitySourceA == UnitMovementSystem.PairVelocitySource.ObservedRoundedAtSpeedLimit ||
                        o.VelocitySourceB == UnitMovementSystem.PairVelocitySource.ObservedRoundedAtSpeedLimit)
                    {
                        if (rounded == 0)
                            TestContext.WriteLine($"rounded tick={tick} epoch={o.Epoch} step={o.HistoryStepA}/{o.HistoryStepB} " +
                                $"observed={o.ObservedA}/{o.ObservedB} accepted={o.VelocityA}/{o.VelocityB}");
                        rounded++;
                    }
                    Assert.That(rig.Navigation.OwnsRoute(nA) && rig.Navigation.OwnsRoute(nB), Is.True);
                    Assert.That(nA.Status == NavigationMoveStatus.Following && nB.Status == NavigationMoveStatus.Following,
                        Is.True);
                    Assert.That(o.TargetA, Is.EqualTo(nA.TargetVersion));
                    Assert.That(o.TargetB, Is.EqualTo(nB.TargetVersion));
                    Assert.That(nA.Constraint.Allows(startA, o.PostApplyA) && nB.Constraint.Allows(startB, o.PostApplyB), Is.True);
                    Assert.That(nA.Constraint.Allows(o.PostApplyA, o.PostOverlapA) &&
                        nB.Constraint.Allows(o.PostApplyB, o.PostOverlapB), Is.True);
                    if (math.distance(o.CandidateA, o.ResolvedA / 30) > .00005f ||
                        math.distance(o.CandidateB, o.ResolvedB / 30) > .00005f) clipped++;
                    double contact = PredictContact(startB - startA, o.PreferredA - o.PreferredB, .7);
                    if (contact <= 2)
                    {
                        conflicts++;
                        if (AcceptedAvoidance(o.PreferredA, o.ResolvedA, o.CandidateA, o.AppliedA) ||
                            AcceptedAvoidance(o.PreferredB, o.ResolvedB, o.CandidateB, o.AppliedB))
                        {
                            if (avoided == 0)
                                TestContext.WriteLine($"conflict gap={gap} tick={tick} epoch={o.Epoch} ttc={contact:F6} " +
                                    $"start={o.StartA}/{o.StartB} preferred={o.PreferredA}/{o.PreferredB} actual={o.VelocityA}/{o.VelocityB} " +
                                    $"source={o.VelocitySourceA}/{o.VelocitySourceB} resolved={o.ResolvedA}/{o.ResolvedB} " +
                                    $"candidate={o.CandidateA}/{o.CandidateB} applied={o.AppliedA}/{o.AppliedB} " +
                                    $"postOverlap={o.PostOverlapA}/{o.PostOverlapB} minimum={o.Minimum:F9}");
                            avoided++;
                        }
                    }
                }
                else
                {
                    Assert.That(o.AppliedA, Is.EqualTo(float2.zero));
                    Assert.That(o.AppliedB, Is.EqualTo(float2.zero));
                    TestContext.WriteLine($"no-apply tick={tick} epoch={o.Epoch} outcome={o.Outcome} solver={o.SolverStatuses} " +
                        $"actual={o.VelocityA}/{o.VelocityB} source={o.VelocitySourceA}/{o.VelocitySourceB} correction={o.CorrectionA}/{o.CorrectionB}");
                    const float dt = 1f / 30;
                    var rawA = previous.ResolvedA * dt;
                    var rawB = previous.ResolvedB * dt;
                    double2 errorA = (double2)o.StartA - previous.StartA - rawA;
                    double2 errorB = (double2)o.StartB - previous.StartB - rawB;
                    TestContext.WriteLine($"input-audit t={(tick + 1) * dt:R} dt={dt:R} previousEpoch={previous.Epoch}/{previous.ObservedEpoch} " +
                        $"command={nA.Command}/{nB.Command} targets={nA.TargetVersion}/{nB.TargetVersion} routes={nA.Slot}:{nA.SlotVersion}/{nB.Slot}:{nB.SlotVersion} " +
                        $"start={previous.StartA}/{previous.StartB} current={o.StartA}/{o.StartB} " +
                        $"priorOutcome={previous.Outcome} priorCorrection={previous.CorrectionA}/{previous.CorrectionB} " +
                        $"endpointMatch={previous.PostOverlapA.Equals(o.StartA)}/{previous.PostOverlapB.Equals(o.StartB)} " +
                        $"replayRaw={(previous.StartA + rawA).Equals(o.StartA)}/{(previous.StartB + rawB).Equals(o.StartB)} " +
                        $"priorResolved={previous.ResolvedA}/{previous.ResolvedB} priorApplyVelocity={previous.ApplyVelocityA}/{previous.ApplyVelocityB} " +
                        $"observed={o.ObservedA}/{o.ObservedB} error={errorA}/{errorB} " +
                        $"inputSpeed={math.length((double2)o.VelocityA):R}/{math.length((double2)o.VelocityB):R} " +
                        $"max=.9375 preferred={o.PreferredA}/{o.PreferredB}");
                }
                previous = o;
                if (crossing || tick == 249)
                    TestContext.WriteLine($"course gap={gap} last={tick} passage={crossing} applied={applied} conflicts={conflicts} " +
                        $"avoidance={avoided} clipped={clipped} rounded={rounded} minApply={minApply:F9} minOverlap={minOverlap:F9} " +
                        $"final={rig.Position(units[0])}/{rig.Position(units[1])} outcomes={string.Join("/", outcomes)}");
                if (crossing) return avoided > 0;
            }
            return false;
        }

        private static bool AcceptedAvoidance(float2 preferred, float2 resolved, float2 candidate, float2 applied) =>
            math.distance(preferred, resolved) > .02f && math.length(applied) > .001f &&
            math.distance(candidate, preferred / 30) > .0005f && math.distance(candidate, applied) < .00001f;

        private static double PredictContact(double2 offset, double2 closing, double radius)
        {
            double a = math.lengthsq(closing);
            double b = math.dot(offset, closing);
            double c = math.lengthsq(offset) - radius * radius;
            double discriminant = b * b - a * c;
            if (a <= 0 || b <= 0 || discriminant < 0) return double.PositiveInfinity;
            return (b - math.sqrt(discriminant)) / a;
        }
        [TestCase(false)]
        [TestCase(true)]
        public void ExperimentalOrcaPairBothExecute(bool enabled)
        {
            using var rig = NewPairWorld(false, out var movement);
            Entity a = AddCommanded(rig, new float2(4, 6.5f), new float2(14, 6.5f));
            Entity b = AddCommanded(rig, new float2(7, 6.5f), new float2(1, 6.5f));
            var units = new[] { a, b };
            var observer = AddPairObserver(rig, units);
            if (enabled) movement.ConfigureExperimentalPair(a, b, new float2(1, 0), new float2(-1, 0), true);
            double min = double.PositiveInfinity;
            int active = 0, overlapChanges = 0;
            const int steps = 105;
            for (int step = 0; step < steps; step++)
            {
                var beforeA = rig.Position(a);
                var beforeB = rig.Position(b);
                rig.Step(units);
                var observation = movement.ExperimentalPairObservation;
                var applyA = observer.Positions[0];
                var applyB = observer.Positions[1];
                double segment = PairDistance(beforeA, beforeB, applyA, applyB);
                double overlap = PairDistance(applyA, applyB, rig.Position(a), rig.Position(b));
                min = math.min(min, math.min(segment, overlap));
                if (!applyA.Equals(rig.Position(a)) || !applyB.Equals(rig.Position(b))) overlapChanges++;
                if (enabled)
                {
                    Assert.That(observation.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.Applied), $"step={step}");
                    Assert.That(observation.Solved, Is.True);
                    Assert.That(observation.CommandA, Is.EqualTo(1));
                    Assert.That(observation.CommandB, Is.EqualTo(1));
                    Assert.That(observation.AppliedA, Is.EqualTo(applyA - beforeA));
                    Assert.That(observation.AppliedB, Is.EqualTo(applyB - beforeB));
                    Assert.That(observation.Minimum, Is.EqualTo(segment).Within(1e-8));
                    Assert.That(segment, Is.GreaterThanOrEqualTo(.69998));
                    Assert.That(overlap, Is.GreaterThanOrEqualTo(.69998));
                    active++;
                }
                else Assert.That(observation.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.Off));
            }
            Assert.That(rig.Position(a).x - 4, Is.GreaterThan(enabled ? 2.5f : .1f));
            Assert.That(7 - rig.Position(b).x, Is.GreaterThan(enabled ? 2.5f : .1f));
            if (enabled) Assert.That(rig.Position(a).x, Is.GreaterThan(rig.Position(b).x));
            TestContext.WriteLine($"A/B enabled={enabled} active={active}/{steps} min={min:F9} overlapChanges={overlapChanges} " +
                $"apply={observer.Positions[0]}/{observer.Positions[1]} final={rig.Position(a)}/{rig.Position(b)}");
        }

        [TestCase(5.99f)]
        [TestCase(5.99999f)]
        public void ExperimentalOrcaPairUsesActualNavigationClipping(float frontX)
        {
            using var rig = NewPairWorld(true, out var movement);
            Entity a = AddCommanded(rig, new float2(frontX - .72f, 3.5f), new float2(8, 3.5f));
            Entity b = AddCommanded(rig, new float2(frontX, 3.5f), new float2(8, 3.5f));
            // Pin Following for a one-tick constraint experiment. The constraint is built from
            // the real directed NavGrid. This case does not assert A* can route through the wall.
            foreach (Entity entity in new[] { a, b })
            {
                var nav = new UnitNavigationState
                {
                    Active = true, Owner = entity, Command = 1, TargetVersion = 1, Status = NavigationMoveStatus.Following,
                    Generation = rig.Navigation.Generation,
                    Destination = rig.Target(entity), Steering = rig.Target(entity),
                    Constraint = NavigationMovementConstraint.Create(rig.Grid, new int2(5, 3), new int2(5, 3))
                };
                rig.Manager.SetComponentData(entity, nav);
            }
            var units = new[] { a, b };
            var observer = AddPairObserver(rig, units);
            movement.ConfigureExperimentalPair(a, b, new float2(1, 0), new float2(.8f, 0), true);
            rig.Step(units);
            var result = movement.ExperimentalPairObservation;
            Assert.That(result.Solved, Is.True);
            Assert.That(result.TargetA, Is.EqualTo(1));
            Assert.That(result.TargetB, Is.EqualTo(1));
            Assert.That(result.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.Applied));
            Assert.That(result.CandidateA.x, Is.LessThan(result.ResolvedA.x / 30));
            Assert.That(result.CandidateB.x, Is.LessThan(result.ResolvedB.x / 30));
            Assert.That(observer.Positions[1].x, Is.LessThan(6));
            Assert.That(rig.Position(b).x, Is.LessThan(6));
            Assert.That(result.Minimum, Is.EqualTo(PairDistance(result.StartA, result.StartB,
                observer.Positions[0], observer.Positions[1])).Within(1e-8));
            Assert.That(result.Minimum, Is.GreaterThanOrEqualTo(.69998));
            TestContext.WriteLine($"C resolved={result.ResolvedA}/{result.ResolvedB} candidate={result.CandidateA}/{result.CandidateB} " +
                $"applied={result.AppliedA}/{result.AppliedB} min={result.Minimum:F9} " +
                $"overlap={rig.Position(a) - observer.Positions[0]}/{rig.Position(b) - observer.Positions[1]} final={rig.Position(a)}/{rig.Position(b)}");
        }

        [Test]
        public void ExperimentalOrcaPairUsesRealSpawnSelectionAndCommandReplacement()
        {
            for (int worldIndex = 0; worldIndex < 2; worldIndex++)
            {
                using var rig = new Simulation(OpenGrid(30, 16, (_, _) => true), true, local: true, sortSystems: true);
                rig.ConfigureOccupancyOptions(3, 1f / 30);
                var movement = rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>();
                Assert.That(movement.ExperimentalPairObservation.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.Off));
                var manager = rig.Manager;
                var template = rig.Add(float2.zero);
                manager.AddComponent<Prefab>(template);
                manager.SetComponentData(template, new UnitStats { MovementSpeed = .9375f });
                manager.AddComponentData(template, new WorldRenderBounds());
                var spawner = manager.CreateEntity(typeof(UnitSpawnRequest));
                manager.SetComponentData(spawner, new UnitSpawnRequest
                {
                    Count = 2, Prefab = template, Spacing = 2, Origin = new float3(3.5f, 0, 4.5f)
                });
                rig.Step();
                using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<UnitTag>());
                using var spawned = query.ToEntityArray(Allocator.Temp);
                Assert.That(spawned.Length, Is.EqualTo(2));
                Entity a = rig.Position(spawned[0]).x < rig.Position(spawned[1]).x ? spawned[0] : spawned[1];
                Entity b = a == spawned[0] ? spawned[1] : spawned[0];
                var units = new[] { a, b };
                foreach (Entity unit in units)
                {
                    float2 position = rig.Position(unit);
                    manager.SetComponentData(unit, new WorldRenderBounds
                    {
                        Value = new AABB { Center = new float3(position.x, 0, position.y), Extents = new float3(.25f) }
                    });
                    Assert.That(manager.IsComponentEnabled<UnitMoveTarget>(unit), Is.False);
                    Assert.That(rig.State(unit).Command, Is.Zero);
                }
                var selection = rig.TestWorld.GetOrCreateSystemManaged<UnitSelectionSystem>();
                selection.Clear();
                SelectAt(selection, rig.Position(a), false);
                SelectAt(selection, rig.Position(b), true);
                Assert.That(manager.IsComponentEnabled<UnitSelected>(a) && manager.IsComponentEnabled<UnitSelected>(b), Is.True);
                var observer = AddPairObserver(rig, units);
                rig.Command(new float2(17.5f, 4.5f));
                long requestA = 0, requestB = 0;
                WaitForFollowing(rig, units, ref requestA, ref requestB);
                Assert.That(requestA, Is.Not.Zero);
                Assert.That(requestB, Is.Not.Zero);
                var initialA = rig.State(a);
                var initialB = rig.State(b);
                Assert.That(initialA.Command, Is.EqualTo(initialB.Command));
                Assert.That(initialA.Slot, Is.Not.EqualTo(initialB.Slot));
                float2 beforeA = rig.Position(a), beforeB = rig.Position(b);
                rig.Step(units);
                float2 velocityA = (rig.Position(a) - beforeA) * 30, velocityB = (rig.Position(b) - beforeB) * 30;
                movement.ConfigureExperimentalPair(a, b, velocityA, velocityB, true, allowLegacyFallback: false);
                int applied = 0;
                var firstStart = rig.Position(a);
                double minApply = double.PositiveInfinity, minOverlap = double.PositiveInfinity;
                for (int step = 0; step < 24; step++)
                {
                    beforeA = rig.Position(a);
                    beforeB = rig.Position(b);
                    rig.Step(units);
                    var o = movement.ExperimentalPairObservation;
                    if (step == 0)
                    {
                        Assert.That(o.VelocitySourceA, Is.EqualTo(UnitMovementSystem.PairVelocitySource.Seed));
                        Assert.That(o.VelocityA, Is.EqualTo(velocityA));
                    }
                    if (o.Outcome != UnitMovementSystem.PairOutcome.Applied) continue;
                    if (step != 0) Assert.That(o.VelocitySourceA, Is.Not.EqualTo(UnitMovementSystem.PairVelocitySource.Seed));
                    Assert.That(rig.Navigation.OwnsRoute(rig.State(a)) && rig.Navigation.OwnsRoute(rig.State(b)), Is.True);
                    Assert.That(o.TargetA, Is.EqualTo(rig.State(a).TargetVersion));
                    Assert.That(o.AppliedA, Is.EqualTo(observer.Positions[0] - beforeA));
                    minApply = math.min(minApply, PairDistance(beforeA, beforeB, observer.Positions[0], observer.Positions[1]));
                    minOverlap = math.min(minOverlap, PairDistance(observer.Positions[0], observer.Positions[1], rig.Position(a), rig.Position(b)));
                    if (applied == 0)
                        TestContext.WriteLine($"real identities={a}/{b} ids={manager.GetComponentData<UnitId>(a).Value}/{manager.GetComponentData<UnitId>(b).Value} " +
                            $"command={initialA.Command} targets={o.TargetA}/{o.TargetB} requests={requestA}/{requestB} slots={initialA.Slot}:{initialA.SlotVersion}/{initialB.Slot}:{initialB.SlotVersion} " +
                            $"original={manager.GetComponentData<UnitArrivalState>(a).OriginalSlot}/{manager.GetComponentData<UnitArrivalState>(b).OriginalSlot} " +
                            $"owner=NormalFollowing planned={o.PreferredA}/{o.PreferredB} actual={o.VelocityA}/{o.VelocityB} " +
                            $"resolved={o.ResolvedA}/{o.ResolvedB} candidate={o.CandidateA}/{o.CandidateB} apply={o.AppliedA}/{o.AppliedB}");
                    applied++;
                }
                Assert.That(applied, Is.GreaterThanOrEqualTo(12));
                Assert.That(rig.Position(a).x - firstStart.x, Is.GreaterThan(.4f));
                Assert.That(math.min(minApply, minOverlap), Is.GreaterThanOrEqualTo(.69998));
                TestContext.WriteLine($"real world={worldIndex} applied={applied}/24 minApply={minApply:F9} minOverlap={minOverlap:F9}");

                uint oldVersion = manager.GetComponentData<UnitArrivalState>(a).CommandVersion;
                beforeA = rig.Position(a);
                beforeB = rig.Position(b);
                rig.Command(new float2(21.5f, 4.5f));
                rig.Step(units);
                Assert.That(manager.GetComponentData<UnitArrivalState>(a).CommandVersion, Is.Not.EqualTo(oldVersion));
                Assert.That(movement.ExperimentalPairObservation.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.AbortedOwner));
                Assert.That(movement.ExperimentalPairObservation.AppliedA, Is.EqualTo(float2.zero));
                Assert.That(observer.Positions[0], Is.EqualTo(beforeA));
                Assert.That(observer.Positions[1], Is.EqualTo(beforeB));
                requestA = rig.State(a).RequestId;
                requestB = rig.State(b).RequestId;
                WaitForFollowing(rig, units, ref requestA, ref requestB);
                Assert.That(requestA, Is.Not.Zero);
                Assert.That(requestB, Is.Not.Zero);
                rig.Step(units);
                var replacement = movement.ExperimentalPairObservation;
                Assert.That(replacement.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.Applied));
                Assert.That(replacement.CommandA, Is.EqualTo(manager.GetComponentData<UnitArrivalState>(a).CommandVersion));
                Assert.That(replacement.CommandA, Is.Not.EqualTo(oldVersion));
                Assert.That(replacement.VelocitySourceA, Is.Not.EqualTo(UnitMovementSystem.PairVelocitySource.Seed));
                TestContext.WriteLine($"replacement command={oldVersion}->{replacement.CommandA} requests={requestA}/{requestB} " +
                    $"states={rig.State(a).Status}/{rig.State(b).Status} targets={replacement.TargetA}/{replacement.TargetB} " +
                    $"slots={rig.State(a).Slot}:{rig.State(a).SlotVersion}/{rig.State(b).Slot}:{rig.State(b).SlotVersion} " +
                    $"source={replacement.VelocitySourceA} completedApply={replacement.AppliedA}/{replacement.AppliedB}");
            }
        }

        private static void SelectAt(UnitSelectionSystem selection, float2 position, bool toggle) =>
            selection.SelectSingle(new Ray(new Vector3(position.x, 4, position.y), Vector3.down), 10, toggle);

        private static void WaitForFollowing(Simulation rig, Entity[] units, ref long requestA, ref long requestB)
        {
            for (int tick = 0; tick < 180; tick++)
            {
                if (rig.Navigation.OwnsRoute(rig.State(units[0])) && rig.State(units[0]).Status == NavigationMoveStatus.Following &&
                    rig.Navigation.OwnsRoute(rig.State(units[1])) && rig.State(units[1]).Status == NavigationMoveStatus.Following)
                    return;
                rig.Step(units);
                if (rig.State(units[0]).RequestId != 0) requestA = rig.State(units[0]).RequestId;
                if (rig.State(units[1]).RequestId != 0) requestB = rig.State(units[1]).RequestId;
                System.Threading.Thread.Sleep(1);
            }
            Assert.Fail("No current Following route pair within 180 ticks.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExperimentalOrcaPairInvalidatesObservedPositionChange(bool overlap)
        {
            using var rig = NewPairWorld(false, out var movement);
            Entity a = AddCommanded(rig, new float2(4, 5.5f), new float2(14, 5.5f));
            Entity b = AddCommanded(rig, new float2(overlap ? 4.6f : 6, 5.5f), new float2(1, 5.5f));
            var units = new[] { a, b };
            var observer = AddPairObserver(rig, units);
            movement.ConfigureExperimentalPair(a, b, new float2(1, 0), new float2(-1, 0), true, allowLegacyFallback: false);
            var firstA = rig.Position(a);
            var firstB = rig.Position(b);
            rig.Step(units);
            var apply = observer.Positions[0];
            var endpoint = rig.Position(a);
            double applyMinimum = PairDistance(firstA, firstB, apply, observer.Positions[1]);
            double overlapMinimum = PairDistance(apply, observer.Positions[1], endpoint, rig.Position(b));
            if (overlap)
                Assert.That(endpoint, Is.Not.EqualTo(apply));
            else
            {
                Assert.That(endpoint, Is.EqualTo(apply));
                var transform = rig.Manager.GetComponentData<LocalTransform>(a);
                transform.Position.z += .125f;
                rig.Manager.SetComponentData(a, transform);
            }
            float2 nextStart = rig.Position(a);
            rig.Step(units);
            var result = movement.ExperimentalPairObservation;
            Assert.That(result.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.MissingHistory));
            Assert.That(result.PositionMismatch, Is.True);
            Assert.That(observer.Positions[0], Is.EqualTo(nextStart));
            Assert.That(result.VelocitySourceA, Is.EqualTo(UnitMovementSystem.PairVelocitySource.Unavailable));
            TestContext.WriteLine($"history overlap={overlap} apply={apply} postOverlap={endpoint} " +
                $"applyDelta={apply - firstA} correction={endpoint - apply} net={endpoint - firstA} " +
                $"applyMin={applyMinimum:F9} correctionMin={overlapMinimum:F9} nextStart={nextStart} " +
                $"nextEpoch={result.Epoch} outcome={result.Outcome} nextApply={observer.Positions[0]}");
        }

        [Test]
        public void ExperimentalOrcaPairInvalidatesHistoryAfterZeroDelta()
        {
            using var rig = NewPairWorld(false, out var movement);
            Entity a = AddCommanded(rig, new float2(4, 5.5f), new float2(14, 5.5f));
            Entity b = AddCommanded(rig, new float2(6, 5.5f), new float2(14, 5.5f));
            var units = new[] { a, b };
            var observer = AddPairObserver(rig, units);
            movement.ConfigureExperimentalPair(a, b, float2.zero, float2.zero, true, allowLegacyFallback: false);
            rig.Step(units);
            Assert.That(movement.ExperimentalPairObservation.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.Applied));
            var beforeA = rig.Position(a);
            var beforeB = rig.Position(b);
            rig.ConfigureOccupancyOptions(3, 0);
            rig.Step(units);
            rig.ConfigureOccupancyOptions(3, 1f / 30);
            rig.Step(units);
            Assert.That(movement.ExperimentalPairObservation.Outcome, Is.EqualTo(UnitMovementSystem.PairOutcome.MissingHistory));
            Assert.That(observer.Positions[0], Is.EqualTo(beforeA));
            Assert.That(observer.Positions[1], Is.EqualTo(beforeB));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExperimentalOrcaPairStrictIneligibilityDoesNotRunLegacy(bool third)
        {
            using var rig = NewPairWorld(false, out var movement);
            Entity a = AddCommanded(rig, new float2(3, 5), new float2(14, 5));
            Entity b = AddCommanded(rig, new float2(6, 5), new float2(1, 5));
            if (third) rig.Add(new float2(8, 8));
            else rig.Manager.SetComponentEnabled<UnitMoveTarget>(b, false);
            var units = new[] { a, b };
            var observer = AddPairObserver(rig, units);
            movement.ConfigureExperimentalPair(a, b, float2.zero, float2.zero, true, allowLegacyFallback: false);
            rig.Step(units);
            Assert.That(movement.ExperimentalPairObservation.Outcome, Is.EqualTo(third ?
                UnitMovementSystem.PairOutcome.AbortedIncomplete : UnitMovementSystem.PairOutcome.AbortedOwner));
            Assert.That(observer.Positions[0], Is.EqualTo(new float2(3, 5)));
            Assert.That(observer.Positions[1], Is.EqualTo(new float2(6, 5)));
        }

        [TestCase("epoch")]
        [TestCase("history")]
        [TestCase("solver")]
        [TestCase("infeasible")]
        [TestCase("third")]
        [TestCase("identity")]
        [TestCase("locked")]
        public void ExperimentalOrcaPairRejectsUnsupportedBatch(string kind)
        {
            var expected = kind switch
            {
                "epoch" => UnitMovementSystem.PairOutcome.Stale,
                "history" => UnitMovementSystem.PairOutcome.MissingHistory,
                "solver" => UnitMovementSystem.PairOutcome.SolverRejected,
                "infeasible" => UnitMovementSystem.PairOutcome.Infeasible,
                "locked" => UnitMovementSystem.PairOutcome.ExcludedLegacy,
                _ => UnitMovementSystem.PairOutcome.IncompleteLegacy
            };
            using var rig = NewPairWorld(false, out var movement);
            float separation = kind == "solver" ? .6f : kind == "infeasible" ? .72f : 2;
            Entity a = AddCommanded(rig, new float2(4, 5.5f), new float2(14, 5.5f));
            Entity b = AddCommanded(rig, new float2(4 + separation, 5.5f), new float2(1, 5.5f));
            if (kind == "third") rig.Add(new float2(8, 7));
            if (kind == "locked") rig.Manager.SetComponentEnabled<UnitMoveTarget>(b, false);
            if (kind == "infeasible") rig.Manager.SetComponentData(a, new UnitStats { MovementSpeed = .02f });
            if (kind == "identity")
            {
                rig.Manager.DestroyEntity(b);
                AddCommanded(rig, new float2(6, 5.5f), new float2(1, 5.5f));
            }
            movement.ConfigureExperimentalPair(a, b, new float2(kind == "infeasible" ? .02f : 1, 0),
                new float2(-1, 0), kind != "history");
            if (kind == "epoch") movement.InvalidateNextExperimentalSnapshot();
            var units = kind == "identity" ? new[] { a } : new[] { a, b };
            var observer = AddPairObserver(rig, units);
            var startA = rig.Position(a);
            float2 startB = kind == "identity" ? default : rig.Position(b);
            rig.Step(units);
            var result = movement.ExperimentalPairObservation;
            Assert.That(result.Outcome, Is.EqualTo(expected));
            if (expected is not (UnitMovementSystem.PairOutcome.IncompleteLegacy or UnitMovementSystem.PairOutcome.ExcludedLegacy))
            {
                Assert.That(observer.Positions[0], Is.EqualTo(startA));
                Assert.That(observer.Positions[1], Is.EqualTo(startB));
                Assert.That(result.AppliedA, Is.EqualTo(float2.zero));
                Assert.That(result.AppliedB, Is.EqualTo(float2.zero));
            }
            if (kind == "epoch")
            {
                Assert.That(result.Solved, Is.True);
                Assert.That(rig.Position(a), Is.EqualTo(startA));
                Assert.That(rig.Position(b), Is.EqualTo(startB));
            }
            TestContext.WriteLine($"D/control {kind} epoch={result.Epoch} outcome={result.Outcome} solved={result.Solved} " +
                $"applyA={observer.Positions[0] - startA} postOverlapA={rig.Position(a) - observer.Positions[0]}");
        }

        private static Simulation NewPairWorld(bool navigation, out UnitMovementSystem movement)
        {
            var rig = new Simulation(OpenGrid(18, 12, (x, _) => !navigation || x < 6), navigation, local: true, sortSystems: true);
            rig.ConfigureOccupancyOptions(3, 1f / 30);
            movement = rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>();
            // Run real movement, spatial grid, and overlap. Fixed commands/Following inputs are
            // held between ticks to isolate the Movement stage and its authority boundary.
            rig.Navigation.Enabled = false;
            rig.TestWorld.GetExistingSystemManaged<UnitStuckDetectionSystem>().Enabled = false;
            return rig;
        }

        private static Entity AddCommanded(Simulation rig, float2 position, float2 goal)
        {
            Entity entity = rig.Add(position);
            rig.Manager.SetComponentData(entity, new UnitStats { MovementSpeed = 1 });
            rig.Manager.SetComponentData(entity, new UnitMoveTarget { DestinationXZ = goal });
            rig.Manager.SetComponentEnabled<UnitMoveTarget>(entity, true);
            rig.Manager.SetComponentData(entity, new UnitArrivalState { CommandVersion = 1, OriginalSlot = goal });
            return entity;
        }

        private static PrototypeMovementObserver AddPairObserver(Simulation rig, Entity[] units)
        {
            var observer = rig.TestWorld.CreateSystemManaged<PrototypeMovementObserver>();
            observer.Units = units;
            observer.Positions = new float2[units.Length];
            var group = rig.TestWorld.GetExistingSystemManaged<SimulationSystemGroup>();
            group.AddSystemToUpdateList(observer);
            group.SortSystems();
            return observer;
        }

        private static double PairDistance(float2 startA, float2 startB, float2 endA, float2 endB)
        {
            double2 start = (double2)startB - startA;
            double2 change = (double2)endB - endA - start;
            double squared = math.lengthsq(change);
            double t = squared == 0 ? 0 : math.clamp(-math.dot(start, change) / squared, 0, 1);
            return math.length(start + t * change);
        }
    }
}
#endif
