#if UNITY_EDITOR
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using GroupOutcome = ProjectLegion.Gameplay.UnitMovementSystem.GroupOutcome;

namespace ProjectLegion.Gameplay.Tests
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(UnitOverlapResolutionSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    internal partial class ExperimentalGroupPostOverlapObserver : SystemBase
    {
        private UnitMovementSystem _movement;
        protected override void OnCreate() => _movement = World.GetExistingSystemManaged<UnitMovementSystem>();
        protected override void OnUpdate() =>
            Dependency = _movement.ScheduleExperimentalGroupObservation(GetComponentLookup<LocalTransform>(true), Dependency);
        internal void CompleteForTest() => Dependency.Complete();
    }

    public sealed partial class RtsUnitNavigationTests
    {
        [TestCase("nonfinite-steering")]
        [TestCase("nonfinite-position")]
        [TestCase("target-version")]
        [TestCase("route-version")]
        [TestCase("unverified-route-version")]
        [TestCase("route-owner")]
        [TestCase("missing-target")]
        [TestCase("static-clip")]
        [TestCase("static-edge")]
        public void FinalApproachCandidateControlledNegative(string scenario)
        {
            bool staticClip = scenario.StartsWith("static", System.StringComparison.Ordinal);
            using var rig = new Simulation(OpenGrid(10, 8, (_, z) => !staticClip || z < 4),
                true, local: true, sortSystems: true);
            rig.ConfigureOccupancyOptions(0, 1f / 30f);
            var manager = rig.Manager;
            var movement = rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>();
            Entity unit = rig.Add(new float2(1.5f, 3.5f));
            movement.ConfigureFinalApproachTrace(unit);
            rig.Command(new float2(5.5f, 3.5f));
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.FinalApproach, unit);
            var nav = rig.State(unit);
            Assert.That(rig.Navigation.OwnsRoute(nav), Is.True);
            var preceding = manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit);
            Assert.That(preceding.Committed, Is.True);
            var before = manager.GetComponentData<LocalTransform>(unit);
            var input = before;
            var originalStats = manager.GetComponentData<UnitStats>(unit);
            var originalTarget = manager.GetComponentData<UnitMoveTarget>(unit);
            var originalArrival = manager.GetComponentData<UnitArrivalState>(unit);
            var invalidNav = nav;
            // Change one input after the real route transition. Run only production Movement
            // so Navigation cannot repair this controlled invalid snapshot before it is read.
            switch (scenario)
            {
                case "nonfinite-steering": invalidNav.Steering.x = float.NaN; break;
                case "nonfinite-position":
                    input.Position.x = float.PositiveInfinity;
                    manager.SetComponentData(unit, input);
                    break;
                case "target-version": invalidNav.TargetVersion = 0; break;
                case "route-version": invalidNav.SlotVersion = 0; break;
                case "unverified-route-version": invalidNav.SlotVersion++; break;
                case "route-owner": invalidNav.Owner = Entity.Null; break;
                case "missing-target": manager.RemoveComponent<UnitMoveTarget>(unit); break;
                case "static-edge":
                    input.Position.z = math.asfloat(math.asint(4f) - 1);
                    manager.SetComponentData(unit, input);
                    goto case "static-clip";
                case "static-clip":
                    invalidNav.Steering = new float2(before.Position.x, 5.5f);
                    manager.SetComponentData(unit, new UnitStats { MovementSpeed = 30 });
                    break;
            }
            manager.SetComponentData(unit, invalidNav);
            try
            {
                movement.Update();
                manager.CompleteDependencyBeforeRO<LocalTransform>();
                var actual = manager.GetComponentData<LocalTransform>(unit);
                var sample = manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit);
                Assert.That(manager.GetComponentData<UnitArrivalState>(unit), Is.EqualTo(originalArrival));
                var afterNav = rig.State(unit);
                Assert.That(math.asint(afterNav.Steering), Is.EqualTo(math.asint(invalidNav.Steering)));
                Assert.That((afterNav.Owner, afterNav.Command, afterNav.TargetVersion, afterNav.Slot, afterNav.SlotVersion, afterNav.Status),
                    Is.EqualTo((invalidNav.Owner, invalidNav.Command, invalidNav.TargetVersion, invalidNav.Slot, invalidNav.SlotVersion, invalidNav.Status)));
                if (scenario == "missing-target")
                {
                    Assert.That(sample.Epoch, Is.EqualTo(preceding.Epoch));
                    Assert.That(sample.Epoch, Is.LessThan(movement.FinalTraceEpoch));
                    Assert.That(math.asint(actual.Position), Is.EqualTo(math.asint(input.Position)));
                }
                else
                {
                    Assert.That(sample.Epoch, Is.GreaterThan(preceding.Epoch));
                    if (scenario.StartsWith("nonfinite", System.StringComparison.Ordinal))
                    {
                        Assert.That(sample.Committed, Is.False);
                        Assert.That(sample.EndpointAvailable, Is.False);
                        Assert.That(sample.Status, Is.EqualTo(UnitMovementSystem.FinalApproachTraceStatus.Invalid));
                        Assert.That(math.asint(actual.Position), Is.EqualTo(math.asint(input.Position)));
                        Assert.That(math.asint(actual.Rotation.value), Is.EqualTo(math.asint(input.Rotation.value)));
                    }
                    else if (staticClip)
                    {
                        Assert.That(sample.Committed, Is.True);
                        Assert.That(sample.EndpointAvailable, Is.True);
                        Assert.That(sample.RequestedStaticLegal, Is.False);
                        Assert.That(sample.CandidateStaticLegal, Is.True);
                        Assert.That(sample.RequestedStep, Is.Not.EqualTo(sample.Displacement));
                        if (scenario == "static-edge")
                        {
                            TestContext.WriteLine($"boundary requested={sample.RequestedStep} allowed={sample.Displacement} alternative={sample.UsedAlternativeStep} actual={actual.Position.xz}");
                            Assert.That(sample.UsedAlternativeStep, Is.True);
                            Assert.That(sample.Status, Is.EqualTo(UnitMovementSystem.FinalApproachTraceStatus.Moved));
                        }
                        else Assert.That(actual.Position.z, Is.GreaterThan(input.Position.z).And.LessThan(4));
                        Assert.That(rig.Grid.TryWorldToCell(actual.Position.xz, out var cell) &&
                            rig.Grid.AsReadOnly().IsWalkable(cell), Is.True);
                        Assert.That(math.asint(sample.Endpoint), Is.EqualTo(math.asint(actual.Position.xz)));
                    }
                    else if (scenario == "unverified-route-version")
                    {
                        Assert.That(rig.Navigation.OwnsRoute(invalidNav), Is.False);
                        Assert.That(actual.Position.x, Is.GreaterThan(before.Position.x));
                    }
                    else
                    {
                        Assert.That(sample.Status, Is.EqualTo(UnitMovementSystem.FinalApproachTraceStatus.StaleRoute));
                        Assert.That(sample.CandidateComputed || sample.Committed, Is.False);
                        Assert.That(actual.Position.x, Is.GreaterThan(before.Position.x),
                            "The diagnostic must not alter the original Legacy write.");
                    }
                }
                TestContext.WriteLine($"negative={scenario} command={invalidNav.Command} target={invalidNav.TargetVersion} owner={invalidNav.Owner} route={invalidNav.Slot}/{invalidNav.SlotVersion} epoch={preceding.Epoch}->{sample.Epoch} current={movement.FinalTraceEpoch} status={sample.Status} observedCommit={sample.Committed} input={math.asint(input.Position.xz)} apply={math.asint(actual.Position.xz)} rotation={math.asint(actual.Rotation.value)}");
                if (sample.EndpointAvailable && sample.Epoch == movement.FinalTraceEpoch)
                    TestContext.WriteLine($"geometry requested={sample.RequestedStep} allowed={sample.Displacement} endpoint={math.asint(sample.Endpoint)} requestedStaticLegal={sample.RequestedStaticLegal} candidateStaticLegal={sample.CandidateStaticLegal} alternative={sample.UsedAlternativeStep} overlap=not-run");
            }
            finally
            {
                manager.SetComponentData(unit, before);
                manager.SetComponentData(unit, nav);
                manager.SetComponentData(unit, originalStats);
                if (!manager.HasComponent<UnitMoveTarget>(unit)) manager.AddComponentData(unit, originalTarget);
            }
        }

        [TestCase(0, 1)]
        [TestCase(0, 2)]
        [TestCase(3, 1)]
        [TestCase(3, 2)]
        public void FinalApproachCandidateLegacyTrace(int options, int replay) =>
            RunFinalApproachTrace(options, replay, capture: false);

        [TestCase(0)]
        [TestCase(3)]
        public void FinalApproachCandidatePreApplyCapture(int options) =>
            RunFinalApproachTrace(options, 1, capture: true);

        private static void RunFinalApproachTrace(int options, int replay, bool capture)
        {
            using var rig = new Simulation(OpenGrid(12, 10, (_, _) => true), true, local: true, sortSystems: true);
            rig.ConfigureOccupancyOptions(options, 1f / 30f);
            var manager = rig.Manager;
            Entity unit = rig.Add(new float2(3.5f, 3.5f));
            Entity other = rig.Add(new float2(3.5f, 6.5f));
            var movement = rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>();
            if (capture) movement.ConfigureFinalApproachTrace(unit);
            foreach (Entity entity in new[] { unit, other })
            {
                manager.SetComponentData(entity, new UnitStats { MovementSpeed = .9375f });
                float2 position = rig.Position(entity);
                manager.AddComponentData(entity, new WorldRenderBounds
                {
                    Value = new AABB { Center = new float3(position.x, 0, position.y), Extents = new float3(.25f) }
                });
            }
            var selection = rig.TestWorld.GetOrCreateSystemManaged<UnitSelectionSystem>();
            SelectAt(selection, rig.Position(other), false);
            rig.Command(new float2(10.5f, 6.5f));
            rig.Step(unit, other);
            SelectAt(selection, rig.Position(unit), false);
            rig.Command(new float2(6.5f, 3.5f));
            var observer = AddPairObserver(rig, new[] { unit, other });
            bool following = false, arrived = false;
            int finalTicks = 0;
            int motionTick = 0;
            long request = 0;
            TestContext.WriteLine($"fixture options={options} replay={replay} dt={math.asint(1f / 30f)} speed={math.asint(.9375f)} initialPosition={math.asint(rig.Position(unit))} initialRotation={math.asint(manager.GetComponentData<LocalTransform>(unit).Rotation.value)}");
            for (int tick = 0; tick < 220; tick++)
            {
                var before = manager.GetComponentData<LocalTransform>(unit);
                var otherBefore = rig.Position(other);
                rig.Step(unit, other);
                var nav = rig.State(unit);
                if (nav.RequestId != 0) request = nav.RequestId;
                following |= nav.Status == NavigationMoveStatus.Following && rig.Navigation.OwnsRoute(nav);
                var arrival = manager.GetComponentData<UnitArrivalState>(unit);
                bool enabled = manager.IsComponentEnabled<UnitMoveTarget>(unit);
                if (capture)
                {
                    var sample = manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit);
                    if (nav.Status == NavigationMoveStatus.FinalApproach)
                    {
                        Assert.That(sample.Epoch, Is.EqualTo(movement.FinalTraceEpoch));
                        Assert.That(sample.Entity, Is.EqualTo(unit));
                        Assert.That(sample.UnitId, Is.EqualTo(manager.GetComponentData<UnitId>(unit).Value));
                        Assert.That(sample.RouteOwner, Is.EqualTo(unit));
                        Assert.That(sample.RouteVersion, Is.EqualTo(nav.SlotVersion));
                        Assert.That(sample.RouteSlot, Is.EqualTo(nav.Slot));
                        Assert.That(sample.NavigationCommand, Is.EqualTo(nav.Command));
                        Assert.That(sample.TargetVersion, Is.EqualTo(nav.TargetVersion));
                        Assert.That(sample.ArrivalCommand, Is.EqualTo(arrival.CommandVersion));
                        Assert.That(sample.Owner, Is.EqualTo(NavigationMoveStatus.FinalApproach));
                        Assert.That(sample.CandidateComputed && sample.Committed, Is.True);
                        Assert.That(math.asint(sample.Start), Is.EqualTo(math.asint(before.Position.xz)));
                        Assert.That(math.asint(sample.InputRotation.value), Is.EqualTo(math.asint(before.Rotation.value)));
                        Assert.That(math.asint(sample.Endpoint), Is.EqualTo(math.asint(observer.Positions[0])));
                        Assert.That(math.asint(sample.Displacement), Is.EqualTo(math.asint(observer.Positions[0] - before.Position.xz)));
                        Assert.That(math.asint(sample.ActualEndpoint), Is.EqualTo(math.asint(observer.Positions[0])));
                        Assert.That(sample.TargetEnabledAfter, Is.EqualTo(enabled));
                        Assert.That(sample.ArrivalAfter, Is.EqualTo(arrival.Status));
                        var expectedStatus = enabled ? UnitMovementSystem.FinalApproachTraceStatus.Moved :
                            UnitMovementSystem.FinalApproachTraceStatus.Completed;
                        Assert.That(sample.Status, Is.EqualTo(expectedStatus));
                        TestContext.WriteLine($"candidate {finalTicks} entity={sample.Entity} id={sample.UnitId} spawn={sample.SpawnGeneration} epoch={sample.Epoch} status={sample.Status} turn={math.asint(sample.TurnDirection)} preApply={math.asint(sample.Endpoint)} actual={math.asint(sample.ActualEndpoint)} actualRotation={math.asint(sample.ActualRotation.value)} overlap={math.asint(rig.Position(unit))}");
                    }
                    else if (sample.Epoch == movement.FinalTraceEpoch)
                    {
                        Assert.That(sample.Committed, Is.False);
                        Assert.That(sample.CandidateComputed, Is.False);
                    }
                    if (nav.Status == NavigationMoveStatus.Arrived)
                        Assert.That(sample.Epoch, Is.LessThan(movement.FinalTraceEpoch));
                }
                if (!observer.Positions[0].Equals(before.Position.xz))
                {
                    var orientation = manager.GetComponentData<LocalTransform>(unit).Rotation;
                    TestContext.WriteLine($"motion {++motionTick} owner={nav.Status} start={math.asint(before.Position.xz)} inputRotation={math.asint(before.Rotation.value)} steering={math.asint(nav.Steering)} relative={math.asint(nav.Steering - before.Position.xz)} apply={math.asint(observer.Positions[0])} actualStep={math.asint(observer.Positions[0] - before.Position.xz)} rotation={math.asint(orientation.value)} command={nav.Command}/{arrival.CommandVersion} target={nav.TargetVersion} route={nav.Slot}/{nav.SlotVersion}/{nav.Cursor}");
                }
                if (nav.Status == NavigationMoveStatus.FinalApproach)
                {
                    Assert.That(rig.Navigation.OwnsRoute(nav), Is.True);
                    var after = manager.GetComponentData<LocalTransform>(unit);
                    var steer = manager.GetComponentData<UnitAvoidanceVelocity>(unit);
                    TestContext.WriteLine($"trace {finalTicks++} start={math.asint(before.Position.xz)} apply={math.asint(observer.Positions[0])} post={math.asint(after.Position.xz)} rotation={math.asint(after.Rotation.value)} command={nav.Command}/{arrival.CommandVersion} target={nav.TargetVersion} route={nav.Slot}/{nav.SlotVersion}/{nav.Cursor} goal={math.asint(nav.Steering)} arrival={arrival.Status}/{arrival.AlternativeIndex} enabled={enabled} avoidance={steer.Mode}/{math.asint(steer.Velocity)} otherMoved={!otherBefore.Equals(observer.Positions[1])}");
                }
                if (nav.Status == NavigationMoveStatus.Arrived)
                {
                    Assert.That(enabled, Is.False);
                    Assert.That(arrival.Status, Is.EqualTo(ArrivalStatus.OriginalCompleted));
                    Assert.That(rig.Navigation.OwnsRoute(nav), Is.False);
                    arrived = true;
                    break;
                }
                if (!following) System.Threading.Thread.Sleep(1);
            }
            Assert.That(request, Is.Not.Zero);
            Assert.That(following, Is.True);
            Assert.That(finalTicks, Is.GreaterThan(1));
            Assert.That(arrived, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FinalApproachCandidateDoesNotPublishHeldOrExcludedMovement(bool closeEnoughToHold)
        {
            using var rig = new Simulation(OpenGrid(8, 8, (_, _) => true), true, local: true, sortSystems: true);
            rig.ConfigureOccupancyOptions(0, 1f / 30f);
            var manager = rig.Manager;
            var movement = rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>();
            float2 goal = new float2(4.5f, 3.5f);
            Entity unit = rig.Add(new float2(1.25f, 3.5f));
            Entity blocker = rig.Add(goal);
            if (closeEnoughToHold)
                manager.SetComponentData(unit, new UnitStats { MovementSpeed = 30 });
            manager.SetComponentEnabled<UnitSelected>(blocker, false);
            movement.ConfigureFinalApproachTrace(unit);
            rig.Command(goal);
            int held = 0;
            var expected = closeEnoughToHold ? UnitMovementSystem.FinalApproachTraceStatus.Held :
                UnitMovementSystem.FinalApproachTraceStatus.Stationary;
            for (int tick = 0; tick < 120; tick++)
            {
                rig.Step(unit);
                var sample = manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit);
                if (sample.Epoch == movement.FinalTraceEpoch &&
                    sample.Status == expected)
                {
                    Assert.That(sample.Committed, Is.EqualTo(!closeEnoughToHold));
                    if (sample.Committed)
                    {
                        Assert.That(sample.CandidateComputed, Is.True);
                        Assert.That(sample.EndpointAvailable && sample.RequestedStaticLegal && sample.CandidateStaticLegal, Is.True);
                        Assert.That(sample.RequestedStep, Is.Not.EqualTo(float2.zero));
                        Assert.That(sample.Displacement, Is.EqualTo(float2.zero));
                    }
                    Assert.That(rig.Position(unit), Is.EqualTo(sample.Start));
                    held++;
                }
                if (held == 3) break;
                if (rig.Navigation.PendingCount > 0) System.Threading.Thread.Sleep(1);
            }
            Assert.That(held, Is.EqualTo(3));
            Assert.That(rig.State(unit).Status, Is.EqualTo(NavigationMoveStatus.FinalApproach));
            var blocked = manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit);
            TestContext.WriteLine($"blocked final status={expected} windows={held} requested={blocked.RequestedStep} allowed={blocked.Displacement} requestedStaticLegal={blocked.RequestedStaticLegal} candidateStaticLegal={blocked.CandidateStaticLegal} alternative={blocked.UsedAlternativeStep}");
            ulong finishedIntent = rig.State(unit).Command;
            ulong previousEpoch = movement.FinalTraceEpoch;
            rig.Command(new float2(1.5f, 3.5f));
            rig.Step(unit);
            var replaced = manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit);
            Assert.That(rig.State(unit).Command, Is.Not.EqualTo(finishedIntent));
            Assert.That(replaced.Epoch, Is.GreaterThan(previousEpoch));
            Assert.That(replaced.Status, Is.EqualTo(UnitMovementSystem.FinalApproachTraceStatus.NotEligible));
            Assert.That(replaced.CandidateComputed || replaced.Committed, Is.False);
            TestContext.WriteLine($"replaced command={finishedIntent}->{rig.State(unit).Command} epoch={previousEpoch}->{replaced.Epoch} status={replaced.Status}");
            manager.SetComponentData(unit, new UnitId { Value = 99 });
            rig.Step(unit);
            var invalidIdentity = manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit);
            Assert.That(invalidIdentity.Status, Is.EqualTo(UnitMovementSystem.FinalApproachTraceStatus.StaleIdentity));
            Assert.That(invalidIdentity.CandidateComputed || invalidIdentity.Committed, Is.False);
            manager.SetComponentEnabled<UnitMoveTarget>(unit, false);
            rig.Step(unit);
            Assert.That(manager.GetComponentData<UnitMovementSystem.FinalApproachTrace>(unit).Epoch,
                Is.LessThan(movement.FinalTraceEpoch));
        }

        [TestCase(3, false)]
        [TestCase(3, true)]
        [TestCase(6, false)]
        public void ExperimentalOrcaGroupCrossing(int count, bool locked)
        {
            using var rig = NewPairWorld(false, out var movement);
            var starts = new float2[count];
            var goals = new float2[count];
            var velocities = new float2[count];
            var units = new Entity[count];
            for (int i = 0; i < count; i++)
            {
                if (count == 6)
                {
                    bool east = i < 3;
                    starts[i] = new float2(east ? 5 : 10, 4 + i % 3 * 1.2f + (east ? 0 : .32f));
                    goals[i] = starts[i] + new float2(east ? 7 : -7, 0);
                }
                else
                {
                    starts[i] = i == 0 ? new float2(5.5f, 6) :
                        i == 1 ? new float2(8.5f, 6.44f) : locked ? new float2(7, 5.53f) : new float2(5.5f, 7.2f);
                    goals[i] = i == 0 ? new float2(12, 6) :
                        i == 1 ? new float2(2, 6.44f) : new float2(12, 7.2f);
                }
                bool stationary = locked && i == 2;
                units[i] = stationary ? rig.Add(starts[i]) : AddCommanded(rig, starts[i], goals[i]);
                velocities[i] = stationary ? float2.zero : math.normalize(goals[i] - starts[i]);
            }
            var observer = ConfigureGroup(rig, movement, units, velocities, locked ? 2 : -1);
            bool predictedConflict = false;
            double applyMinimum = double.PositiveInfinity, overlapMinimum = double.PositiveInfinity;
            float deviation = 0;
            int accepted = 0;
            var stagnation = new int[count];
            var longestStagnation = new int[count];
            var reversals = new int[count];
            var signs = new int[count];
            var previous = (float2[])starts.Clone();
            GroupOutcome last = default;
            for (int tick = 0; tick < (count == 6 ? 170 : 140); tick++)
            {
                rig.Step(units);
                observer.CompleteForTest();
                var batch = movement.ExperimentalGroupFrame;
                last = batch.Outcome;
                bool applied = last is GroupOutcome.Applied or GroupOutcome.SafeClipped;
                if (applied)
                {
                    accepted++;
                    Assert.That(batch.Epoch, Is.EqualTo(tick + 1));
                    Assert.That(batch.Writes, Is.EqualTo(count - (locked ? 1 : 0)));
                    applyMinimum = math.min(applyMinimum, VerifyGroupFrame(movement, count));
                }
                else
                {
                    Assert.That(batch.Writes, Is.Zero);
                    if (tick == 0) TestContext.WriteLine($"first rejection={last} unit={batch.FailureA}");
                }
                for (int i = 0; i < count; i++)
                {
                    var a = movement.ExperimentalGroupMemberFrame(i);
                    if (applied)
                    {
                        deviation = math.max(deviation, math.length(a.Input.PreferredVelocity - a.Resolved));
                        Assert.That(a.NeighborCount, Is.EqualTo(count - 1));
                        if (a.AttemptedSolve) Assert.That(a.ConstraintCount, Is.EqualTo(count - 1));
                        for (int j = i + 1; j < count; j++)
                        {
                            var b = movement.ExperimentalGroupMemberFrame(j);
                            const float horizon = UnitMovementSystem.ExperimentalGroupHorizon;
                            predictedConflict |= GroupReferenceDistance(a.Input.Position, b.Input.Position,
                                a.Input.Position + a.Input.PreferredVelocity * horizon,
                                b.Input.Position + b.Input.PreferredVelocity * horizon) < a.Input.Radius + b.Input.Radius;
                        }
                    }
                    Assert.That(a.ObservedEpoch, Is.EqualTo(batch.Epoch));
                    Assert.That(a.PostOverlap, Is.EqualTo(rig.Position(units[i])));
                    if (locked && i == 2)
                    {
                        Assert.That(a.Applied, Is.EqualTo(float2.zero));
                        Assert.That(a.PostOverlap, Is.EqualTo(starts[i]));
                        continue;
                    }
                    float2 axis = math.normalize(goals[i] - starts[i]);
                    float2 step = a.PostOverlap - previous[i];
                    stagnation[i] = math.dot(step, axis) > .001f ? 0 : stagnation[i] + 1;
                    longestStagnation[i] = math.max(longestStagnation[i], stagnation[i]);
                    float lateral = math.dot(step, new float2(-axis.y, axis.x));
                    if (math.abs(lateral) > .001f)
                    {
                        int sign = lateral > 0 ? 1 : -1;
                        if (signs[i] != 0 && signs[i] != sign) reversals[i]++;
                        signs[i] = sign;
                    }
                    previous[i] = a.PostOverlap;
                }
                for (int i = 0; i < count - 1; i++)
                    for (int j = i + 1; j < count; j++)
                    {
                        var a = movement.ExperimentalGroupMemberFrame(i);
                        var b = movement.ExperimentalGroupMemberFrame(j);
                        overlapMinimum = math.min(overlapMinimum, GroupReferenceDistance(
                            a.PostApply, b.PostApply, a.PostOverlap, b.PostOverlap));
                    }
            }
            Assert.That(accepted, Is.GreaterThan(30), $"Last outcome: {last}");
            Assert.That(deviation, Is.GreaterThan(.02f));
            Assert.That(predictedConflict, Is.True);
            Assert.That(overlapMinimum, Is.GreaterThanOrEqualTo(.69998));
            int passed = 0;
            for (int i = 0; i < count; i++)
            {
                if (locked && i == 2) continue;
                float forward = math.dot(rig.Position(units[i]) - starts[i], math.normalize(goals[i] - starts[i]));
                if (forward > (count == 6 ? 3.25f : i == 2 ? 2.1f : 2f)) passed++;
                Assert.That(forward, Is.GreaterThan(.25f));
                TestContext.WriteLine($"unit={i} start={starts[i]} final={rig.Position(units[i])} progress={forward:F4} stagnation={longestStagnation[i]} reversals={reversals[i]}");
            }
            TestContext.WriteLine($"n={count} locked={locked} accepted={accepted} passage={passed} last={last} deviation={deviation:F7} applyMin={applyMinimum:F9} overlapMin={overlapMinimum:F9} bytes={UnitMovementSystem.ExperimentalGroupPayloadBytes(count)} memberBytes={UnitMovementSystem.ExperimentalGroupMemberBytes} neighborBytes={UnitMovementSystem.ExperimentalGroupNeighborBytes} scratchBytes={UnitMovementSystem.ExperimentalGroupScratchBytes}");
        }

        [TestCase("extra", "IncompleteNeighborhood")]
        [TestCase("overflow", "CapacityExceeded")]
        [TestCase("owner", "UnsupportedOwner")]
        [TestCase("mobile", "UnsupportedOwner")]
        [TestCase("missing", "MissingHistory")]
        [TestCase("reuse", "StaleIdentity")]
        [TestCase("external", "ExternalDiscontinuity")]
        [TestCase("overlap", "KnownCorrectedHistory")]
        [TestCase("stale", "StaleEpoch")]
        [TestCase("infeasible", "Infeasible")]
        public void ExperimentalOrcaGroupRejectsWholeBatch(string variant, string outcome)
        {
            using var rig = NewPairWorld(false, out var movement);
            var units = new Entity[variant == "overflow" ? 6 : 3];
            var velocity = new float2[units.Length];
            for (int i = 0; i < units.Length; i++)
                units[i] = AddCommanded(rig, new float2(3, 2 + i * 1.3f), new float2(15, 2 + i * 1.3f));
            if (variant == "mobile") rig.Manager.SetComponentEnabled<UnitMoveTarget>(units[2], false);
            if (variant == "infeasible")
            {
                MoveGroupTestUnit(rig, units[0], new float2(4, 5.5f));
                MoveGroupTestUnit(rig, units[1], new float2(4.72f, 5.5f));
                rig.Manager.SetComponentData(units[0], new UnitStats { MovementSpeed = .02f });
                velocity[0] = new float2(.02f, 0);
                velocity[1] = new float2(-1, 0);
            }
            var observer = ConfigureGroup(rig, movement, units, velocity, variant == "mobile" ? 2 : -1,
                missing: variant == "missing" ? 1 : -1);
            if (variant is not ("missing" or "overlap" or "stale" or "infeasible"))
            {
                rig.Step(units);
                observer.CompleteForTest();
                Assert.That(movement.ExperimentalGroupFrame.Outcome, Is.EqualTo(GroupOutcome.Applied));
            }
            switch (variant)
            {
                case "extra":
                case "overflow": rig.Add(new float2(9, 9)); break;
                case "owner": rig.Manager.SetComponentEnabled<UnitMoveTarget>(units[1], false); break;
                case "mobile": rig.Manager.SetComponentEnabled<UnitMoveTarget>(units[2], true); break;
                case "reuse":
                    rig.Manager.DestroyEntity(units[1]);
                    units[1] = AddCommanded(rig, new float2(3, 3.3f), new float2(15, 3.3f));
                    break;
                case "external": MoveGroupTestUnit(rig, units[1], new float2(3.1f, 3.3f)); break;
                case "stale":
                    observer.Enabled = false;
                    rig.Step(units);
                    observer.Enabled = true;
                    break;
                case "overlap":
                    MoveGroupTestUnit(rig, units[1], new float2(3, 2.6f));
                    rig.Step(units);
                    observer.CompleteForTest();
                    Assert.That(movement.ExperimentalGroupFrame.Outcome, Is.EqualTo(GroupOutcome.InitialOverlap));
                    Assert.That(movement.ExperimentalGroupMemberFrame(0).Correction, Is.Not.EqualTo(float2.zero));
                    break;
            }
            var start = System.Array.ConvertAll(units, rig.Position);
            var preOverlap = AddPairObserver(rig, units);
            rig.Step(units);
            observer.CompleteForTest();
            var frame = movement.ExperimentalGroupFrame;
            Assert.That(frame.Outcome.ToString(), Is.EqualTo(outcome));
            Assert.That(frame.Writes, Is.Zero);
            Assert.That(preOverlap.Positions, Is.EqualTo(start));
            TestContext.WriteLine($"variant={variant} epoch={frame.Epoch} status={frame.Outcome} occupants={frame.Occupants} writes={frame.Writes}");
        }

        [Test]
        public void ExperimentalOrcaGroupRevalidatesProductionClipping()
        {
            using var rig = NewPairWorld(true, out var movement);
            var units = new[]
            {
                AddCommanded(rig, new float2(5.27999f, 3.5f), new float2(8, 3.5f)),
                AddCommanded(rig, new float2(5.99999f, 3.5f), new float2(8, 3.5f)),
                AddCommanded(rig, new float2(5.2f, 6.5f), new float2(8, 6.5f))
            };
            for (int i = 0; i < units.Length; i++)
            {
                var entity = units[i];
                var cell = new int2(5, i == 2 ? 6 : 3);
                rig.Manager.SetComponentData(entity, new UnitNavigationState
                {
                    Active = true, Owner = entity, Command = 1, TargetVersion = 1, Status = NavigationMoveStatus.Following,
                    Generation = rig.Navigation.Generation, Destination = rig.Target(entity), Steering = rig.Target(entity),
                    Constraint = NavigationMovementConstraint.Create(rig.Grid, cell, cell)
                });
            }
            var observer = ConfigureGroup(rig, movement, units,
                new[] { new float2(1, 0), new float2(.8f, 0), new float2(1, 0) });
            rig.Step(units);
            observer.CompleteForTest();
            Assert.That(movement.ExperimentalGroupFrame.Outcome, Is.EqualTo(GroupOutcome.SafeClipped));
            var front = movement.ExperimentalGroupMemberFrame(1);
            Assert.That(front.Candidate.x, Is.LessThan(front.Resolved.x / 30));
            Assert.That(front.PostApply.x, Is.LessThan(6));
            TestContext.WriteLine($"unconstrained={front.Resolved / 30} constrained={front.Candidate} actual={front.Applied} min={VerifyGroupFrame(movement, 3):F9}");
        }

        [Test]
        public void ExperimentalOrcaGroupRealCommandsAndRoutes() => RunGroupCommandsAndRoutes(0);

        [TestCase(1)]
        [TestCase(2)]
        public void ExperimentalOrcaGroupReentersAfterRouteReplacement(int replacements) =>
            RunGroupCommandsAndRoutes(replacements);

        [TestCase(1)]
        [TestCase(2)]
        public void ExperimentalOrcaGroupHistoricalRouteBoundary(int replacements) =>
            RunGroupCommandsAndRoutes(replacements, true);

        private static void RunGroupCommandsAndRoutes(int replacements, bool traceHistoricalWindow = false)
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), true, local: true, sortSystems: true);
            rig.ConfigureOccupancyOptions(3, 1f / 30f);
            var movement = rig.TestWorld.GetExistingSystemManaged<UnitMovementSystem>();
            var manager = rig.Manager;
            Entity prefab = rig.Add(float2.zero);
            manager.AddComponent<Prefab>(prefab);
            manager.AddComponentData(prefab, new WorldRenderBounds());
            manager.SetComponentData(prefab, new UnitStats { MovementSpeed = .9375f });
            int count = 3;
            for (int i = 0; i < count; i++)
            {
                var spawner = manager.CreateEntity(typeof(UnitSpawnRequest));
                manager.SetComponentData(spawner, new UnitSpawnRequest
                {
                    Prefab = prefab, Count = 1, Spacing = 1, Origin = new float3(3.5f, 0, 3.5f + 2 * i)
                });
            }
            rig.Step();
            using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<UnitTag>());
            using var spawned = query.ToEntityArray(Allocator.Temp);
            Assert.That(spawned.Length, Is.EqualTo(count));
            var units = spawned.ToArray();
            System.Array.Sort(units, (a, b) => manager.GetComponentData<UnitId>(a).Value.CompareTo(manager.GetComponentData<UnitId>(b).Value));
            var selection = rig.TestWorld.GetOrCreateSystemManaged<UnitSelectionSystem>();
            var requests = new long[count];
            for (int i = 0; i < count; i++)
            {
                float2 start = rig.Position(units[i]);
                manager.SetComponentData(units[i], new WorldRenderBounds
                {
                    Value = new AABB { Center = new float3(start.x, 0, start.y), Extents = new float3(.25f) }
                });
                SelectAt(selection, start, false);
                rig.Command(new float2(17.5f, start.y));
                rig.Step(units);
                CaptureRequests(rig, units, requests);
            }
            for (int tick = 0; tick < 75; tick++)
            {
                rig.Step(units);
                CaptureRequests(rig, units, requests);
                bool ready = true;
                for (int i = 0; i < count; i++)
                {
                    var nav = rig.State(units[i]);
                    ready &= nav.Status == NavigationMoveStatus.Following && rig.Navigation.OwnsRoute(nav);
                }
                if (ready) break;
                System.Threading.Thread.Sleep(1);
            }
            var startPositions = System.Array.ConvertAll(units, rig.Position);
            for (int i = 0; i < count; i++)
            {
                var nav = rig.State(units[i]);
                Assert.That(nav.Status, Is.EqualTo(NavigationMoveStatus.Following));
                Assert.That(rig.Navigation.OwnsRoute(nav), Is.True);
                Assert.That(requests[i], Is.Not.Zero);
                TestContext.WriteLine($"entity={units[i]} request={requests[i]} command={nav.Command} target={nav.TargetVersion} route={nav.Slot}/{nav.SlotVersion}");
            }
            rig.Step(units);
            var velocity = new float2[count];
            for (int i = 0; i < count; i++) velocity[i] = (rig.Position(units[i]) - startPositions[i]) * 30f;
            var observer = ConfigureGroup(rig, movement, units, velocity, reentry: replacements > 0);
            int accepted = 0;
            for (int i = 0; i < 26; i++)
            {
                rig.Step(units);
                observer.CompleteForTest();
                var frame = movement.ExperimentalGroupFrame;
                if (frame.Outcome is not (GroupOutcome.Applied or GroupOutcome.SafeClipped))
                {
                    Assert.That(frame.Writes, Is.Zero);
                    Assert.Fail($"Following batch {i}: {frame.Outcome}, unit {frame.FailureA}");
                }
                accepted++;
                VerifyGroupFrame(movement, count);
            }
            Assert.That(accepted, Is.EqualTo(26));
            for (int i = 0; i < count; i++) Assert.That(rig.Position(units[i]).x - startPositions[i].x, Is.GreaterThan(.5f));
            var originalNav = System.Array.ConvertAll(units, rig.State);
            var preOverlap = AddPairObserver(rig, units);
            ulong interrupted = movement.ExperimentalGroupFrame.Epoch;
            var replacementRequests = new long[count];
            for (int i = 1; i <= math.max(1, replacements); i++)
            {
                var before = System.Array.ConvertAll(units, rig.Position);
                float2 replacementStart = before[i];
                // The test World has no renderer to refresh bounds after the unit moves.
                manager.SetComponentData(units[i], new WorldRenderBounds
                {
                    Value = new AABB { Center = new float3(replacementStart.x, 0, replacementStart.y), Extents = new float3(.25f) }
                });
                SelectAt(selection, replacementStart, false);
                rig.Command(new float2(2.5f, replacementStart.y));
                rig.Step(units);
                CaptureRequests(rig, units, replacementRequests);
                observer.CompleteForTest();
                Assert.That(rig.State(units[i]).Command, Is.Not.EqualTo(originalNav[i].Command));
                Assert.That(movement.ExperimentalGroupFrame.Outcome, Is.EqualTo(GroupOutcome.UnsupportedOwner));
                Assert.That(movement.ExperimentalGroupFrame.Writes, Is.Zero);
                Assert.That(preOverlap.Positions, Is.EqualTo(before));
            }
            TestContext.WriteLine($"Following batches={accepted}; replacement={movement.ExperimentalGroupFrame.Outcome}");
            if (replacements == 0) return;

            int rejected = replacements;
            double minimumApply = double.PositiveInfinity;
            double minimumOverlap = double.PositiveInfinity;
            for (int tick = 0; tick < 75; tick++)
            {
                var before = System.Array.ConvertAll(units, rig.Position);
                rig.Step(units);
                CaptureRequests(rig, units, replacementRequests);
                observer.CompleteForTest();
                var frame = movement.ExperimentalGroupFrame;
                if (frame.Recovery == UnitMovementSystem.GroupRecovery.Accepted)
                {
                    Assert.That(frame.Writes, Is.EqualTo(count));
                    minimumApply = VerifyGroupFrame(movement, count);
                    minimumOverlap = VerifyGroupOverlap(movement, count);
                    Assert.That(movement.ExperimentalGroupMemberFrame(0).Input.Velocity, Is.EqualTo(float2.zero));
                    TestContext.WriteLine($"reentryEpoch={frame.Epoch} latency={frame.Epoch - interrupted} rejectionTicks={rejected}");
                    for (int i = 1; i <= replacements; i++)
                    {
                        var nav = rig.State(units[i]);
                        var member = movement.ExperimentalGroupMemberFrame(i);
                        Assert.That(rig.Navigation.OwnsRoute(nav), Is.True);
                        Assert.That(nav.Command, Is.Not.EqualTo(originalNav[i].Command));
                        Assert.That(nav.TargetVersion, Is.Not.EqualTo(originalNav[i].TargetVersion));
                        Assert.That((nav.Slot, nav.SlotVersion), Is.Not.EqualTo((originalNav[i].Slot, originalNav[i].SlotVersion)));
                        Assert.That(replacementRequests[i], Is.Not.Zero);
                        Assert.That(member.NavigationCommand, Is.EqualTo(nav.Command));
                        Assert.That(member.Input.PreferredVelocity.x, Is.LessThan(0));
                        Assert.That(member.Input.Velocity, Is.EqualTo(float2.zero));
                        Assert.That(member.ObservedRestVelocity, Is.True);
                        TestContext.WriteLine($"replacement unit={i} request={replacementRequests[i]} command={nav.Command} target={nav.TargetVersion} route={nav.Slot}/{nav.SlotVersion}");
                    }
                    var resumedAt = System.Array.ConvertAll(units, rig.Position);
                    // Measure movement on the newly attached segment before the original
                    // C2 eligibility boundary near the next waypoint can intervene.
                    bool sawRejection = false;
                    for (int progressTick = 0; progressTick < (traceHistoricalWindow ? 20 : 12); progressTick++)
                    {
                        var beforeProgress = System.Array.ConvertAll(units, rig.Position);
                        rig.Step(units);
                        observer.CompleteForTest();
                        if (traceHistoricalWindow && movement.ExperimentalGroupFrame.Writes != count)
                        {
                            var rejectedBatch = movement.ExperimentalGroupFrame;
                            if (!sawRejection)
                            {
                                Assert.That(rejectedBatch.Outcome, Is.EqualTo(GroupOutcome.UnsupportedOwner));
                                var excluded = rig.State(units[replacements]);
                                Assert.That(excluded.Status, Is.EqualTo(NavigationMoveStatus.FinalApproach));
                                Assert.That(rig.Navigation.OwnsRoute(excluded), Is.True);
                                Assert.That(math.distance(excluded.Steering, beforeProgress[replacements]), Is.GreaterThan(.03125f));
                            }
                            sawRejection = true;
                            Assert.That(rejectedBatch.Writes, Is.Zero);
                            Assert.That(preOverlap.Positions, Is.EqualTo(beforeProgress));
                            TestContext.WriteLine($"historical step={progressTick + 1} epoch={rejectedBatch.Epoch} status={rejectedBatch.Outcome}/{rejectedBatch.Recovery} failedId={rejectedBatch.FailureA}");
                            for (int i = 0; i < count; i++)
                            {
                                var nav = rig.State(units[i]);
                                var entry = movement.ExperimentalGroupMemberFrame(i);
                                float speed = manager.GetComponentData<UnitStats>(units[i]).MovementSpeed;
                                TestContext.WriteLine($"entity={units[i]} id={entry.Input.Id} nav={nav.Status} cursor={nav.Cursor}/{nav.Count} owner={nav.Owner}/{entry.Owner} command={nav.Command}/{entry.CommandVersion} target={nav.TargetVersion} route={nav.Slot}/{nav.SlotVersion} request={nav.RequestId} owns={rig.Navigation.OwnsRoute(nav)} distance={math.distance(nav.Steering, beforeProgress[i]):R} limit={speed / 30:R} start={beforeProgress[i]} apply={entry.Applied} overlap={entry.Correction} observed={entry.ObservedEpoch} velocity={entry.VelocitySource} solved={entry.AttemptedSolve} progress={math.distance(resumedAt[i], rig.Position(units[i])):R}");
                            }
                            continue;
                        }
                        Assert.That(movement.ExperimentalGroupFrame.Writes, Is.EqualTo(count));
                        minimumApply = math.min(minimumApply, VerifyGroupFrame(movement, count));
                        minimumOverlap = math.min(minimumOverlap, VerifyGroupOverlap(movement, count));
                    }
                    if (traceHistoricalWindow) Assert.That(sawRejection, Is.True, "Historical 20-step boundary did not reproduce.");
                    for (int i = 0; i < count; i++)
                    {
                        float progress = (rig.Position(units[i]).x - resumedAt[i].x) * (i > 0 && i <= replacements ? -1 : 1);
                        Assert.That(progress, Is.GreaterThan(.3f));
                        TestContext.WriteLine($"unit={i} progress={progress:F5} arrival={rig.State(units[i]).Status}");
                    }
                    TestContext.WriteLine($"applyMin={minimumApply:F9} overlapMin={minimumOverlap:F9}");
                    return;
                }
                rejected++;
                Assert.That(frame.Writes, Is.Zero);
                Assert.That(preOverlap.Positions, Is.EqualTo(before));
                System.Threading.Thread.Sleep(1);
            }
            Assert.Fail($"No route recovery inside 75 steps: {movement.ExperimentalGroupFrame.Outcome}/{movement.ExperimentalGroupFrame.Recovery}.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExperimentalOrcaGroupDynamicSpawnBoundary(bool overlaps)
        {
            using var rig = NewPairWorld(false, out var movement);
            rig.ConfigureOccupancyOptions(2, 1f / 30f);
            var manager = rig.Manager;
            Entity prefab = rig.Add(float2.zero);
            manager.AddComponent<Prefab>(prefab);
            var units = AddDynamicGroupUnits(rig);
            var observer = ConfigureGroup(rig, movement, units, new float2[3], reentry: true);
            var preOverlap = AddPairObserver(rig, units);
            ObserveDynamicGroupApproach(rig, movement, observer, units);

            var before = System.Array.ConvertAll(units, rig.Position);
            var spawn = manager.CreateEntity(typeof(UnitSpawnRequest));
            manager.SetComponentData(spawn, new UnitSpawnRequest
            {
                Prefab = prefab, Count = 1, Spacing = 1,
                Origin = new float3(before[0].x + (overlaps ? .45f : 1.2f), 0, before[0].y)
            });
            using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<UnitTag>());
            rig.Step(units);
            observer.CompleteForTest();
            using var occupants = query.ToEntityArray(Allocator.Temp);
            Assert.That(occupants.Length, Is.EqualTo(4));
            Entity entrant = Entity.Null;
            foreach (Entity occupant in occupants)
                if (System.Array.IndexOf(units, occupant) < 0) entrant = occupant;
            Assert.That(entrant, Is.Not.EqualTo(Entity.Null));
            Assert.That(manager.IsComponentEnabled<UnitMoveTarget>(entrant), Is.False);
            Assert.That(preOverlap.Positions, Is.EqualTo(before));
            var batch = movement.ExperimentalGroupFrame;
            Assert.That(batch.Outcome, Is.EqualTo(GroupOutcome.IncompleteNeighborhood));
            Assert.That(batch.Writes, Is.Zero);
            Assert.That(batch.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Blocked));
            Assert.That(math.length(movement.ExperimentalGroupMemberFrame(0).Correction),
                overlaps ? Is.GreaterThan(.01f) : Is.EqualTo(0f));
            for (int i = 1; i < units.Length; i++)
                Assert.That(movement.ExperimentalGroupMemberFrame(i).Correction, Is.EqualTo(float2.zero));
            LogDynamicBoundary(movement, "spawn");

            manager.DestroyEntity(entrant);
            for (int tick = 0; tick < 4; tick++)
            {
                before = System.Array.ConvertAll(units, rig.Position);
                rig.Step(units);
                observer.CompleteForTest();
                batch = movement.ExperimentalGroupFrame;
                Assert.That(batch.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Blocked));
                Assert.That(batch.Writes, Is.Zero);
                Assert.That(preOverlap.Positions, Is.EqualTo(before));
                for (int i = 0; i < units.Length; i++)
                    Assert.That(movement.ExperimentalGroupMemberFrame(i).AttemptedSolve, Is.False);
                LogDynamicBoundary(movement, "after-entrant-removed");
                if (overlaps && tick == 0) Assert.That(batch.Outcome, Is.EqualTo(GroupOutcome.KnownCorrectedHistory));
            }
        }

        [TestCase("external")]
        [TestCase("disabled-owner")]
        public void ExperimentalOrcaGroupMixedVelocityEvidence(string variant)
        {
            using var rig = NewPairWorld(false, out var movement);
            var units = AddDynamicGroupUnits(rig);
            var observer = ConfigureGroup(rig, movement, units, new float2[3], reentry: true);
            var preOverlap = AddPairObserver(rig, units);
            ObserveDynamicGroupApproach(rig, movement, observer, units);
            if (variant == "external")
                MoveGroupTestUnit(rig, units[1], rig.Position(units[1]) + new float2(.01f, 0));
            else rig.Manager.SetComponentEnabled<UnitMoveTarget>(units[1], false);
            var before = System.Array.ConvertAll(units, rig.Position);
            rig.Step(units);
            observer.CompleteForTest();
            var batch = movement.ExperimentalGroupFrame;
            Assert.That(batch.Outcome, Is.EqualTo(variant == "external" ?
                GroupOutcome.ExternalDiscontinuity : GroupOutcome.UnsupportedOwner));
            Assert.That(batch.Writes, Is.Zero);
            Assert.That(preOverlap.Positions, Is.EqualTo(before));
            Assert.That(movement.ExperimentalGroupMemberFrame(0).VelocitySource,
                Is.Not.EqualTo(UnitMovementSystem.PairVelocitySource.Unavailable));
            Assert.That(movement.ExperimentalGroupMemberFrame(1).VelocitySource,
                Is.EqualTo(UnitMovementSystem.PairVelocitySource.Unavailable));
            for (int i = 0; i < units.Length; i++)
                Assert.That(movement.ExperimentalGroupMemberFrame(i).AttemptedSolve, Is.False);
            LogDynamicBoundary(movement, variant);

            if (variant == "disabled-owner")
                rig.Manager.SetComponentEnabled<UnitMoveTarget>(units[1], true);
            rig.Step(units);
            observer.CompleteForTest();
            batch = movement.ExperimentalGroupFrame;
            if (variant == "external")
            {
                Assert.That(batch.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Blocked));
                Assert.That(batch.Writes, Is.Zero);
                Assert.That(preOverlap.Positions, Is.EqualTo(before));
            }
            else
            {
                Assert.That(batch.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Accepted));
                Assert.That(batch.Writes, Is.EqualTo(units.Length));
                for (int i = 0; i < units.Length; i++)
                    Assert.That(movement.ExperimentalGroupMemberFrame(i).ObservedRestVelocity, Is.True);
                VerifyGroupFrame(movement, units.Length);
                VerifyGroupOverlap(movement, units.Length);
            }
            LogDynamicBoundary(movement, "next-tick");
        }

        private static Entity[] AddDynamicGroupUnits(Simulation rig)
        {
            var units = new Entity[3];
            for (int i = 0; i < units.Length; i++)
            {
                float y = 3 + 2 * i;
                units[i] = AddCommanded(rig, new float2(3, y), new float2(15, y));
                // Keep fixture identities disjoint from the production spawn serial.
                rig.Manager.SetComponentData(units[i], new UnitId { Value = (ulong)(100 + i) });
            }
            return units;
        }

        private static void ObserveDynamicGroupApproach(Simulation rig, UnitMovementSystem movement,
            ExperimentalGroupPostOverlapObserver observer, Entity[] units)
        {
            double minimum = double.PositiveInfinity;
            for (int tick = 0; tick < 12; tick++)
            {
                rig.Step(units);
                observer.CompleteForTest();
                Assert.That(movement.ExperimentalGroupFrame.Writes, Is.EqualTo(units.Length));
                minimum = math.min(minimum, VerifyGroupFrame(movement, units.Length));
                VerifyGroupOverlap(movement, units.Length);
                for (int i = 0; i < units.Length; i++)
                    Assert.That(movement.ExperimentalGroupMemberFrame(i).Correction, Is.EqualTo(float2.zero));
            }
            TestContext.WriteLine($"baseline active=12 applyMin={minimum:F9} progressA={rig.Position(units[0]).x - 3:R}");
        }

        private static void LogDynamicBoundary(UnitMovementSystem movement, string phase)
        {
            var batch = movement.ExperimentalGroupFrame;
            TestContext.WriteLine($"phase={phase} epoch={batch.Epoch} outcome={batch.Outcome}/{batch.Recovery} occupants={batch.Occupants} writes={batch.Writes} legacyFallback=false");
            for (int i = 0; i < 3; i++)
            {
                var member = movement.ExperimentalGroupMemberFrame(i);
                TestContext.WriteLine($"entity={member.Entity} id={member.Input.Id} command={member.CommandVersion}/{member.NavigationCommand} target={member.TargetVersion} route={member.RouteSlot}/{member.RouteVersion} owner={member.Owner} history={member.VelocitySource} observed={member.ObservedEpoch} start={member.Input.Position} apply={member.PostApply} overlap={member.PostOverlap} correction={member.Correction}");
            }
        }

        [TestCase("both")]
        [TestCase("locked")]
        [TestCase("external")]
        [TestCase("stale")]
        [TestCase("identity")]
        [TestCase("command")]
        [TestCase("stop-corrected")]
        public void ExperimentalOrcaGroupControlledOverlapReentry(string variant)
        {
            using var rig = NewPairWorld(false, out var movement);
            bool locked = variant == "locked";
            var units = new[]
            {
                AddCommanded(rig, new float2(1.125f, 5.5f), new float2(12, 5.5f)),
                locked ? rig.Add(new float2(1.5f, 5.5f)) : AddCommanded(rig, new float2(1.5f, 5.5f), new float2(13, 5.5f)),
                AddCommanded(rig, new float2(3, 8.5f), new float2(14, 8.5f))
            };
            // A small correction speed makes consecutive real Overlap samples observable.
            var settings = OverlapResolutionSettings.Default;
            settings.CorrectionStrength = 1;
            settings.MaxCorrectionSpeed = .9375f;
            rig.TestWorld.GetExistingSystemManaged<UnitOverlapResolutionSystem>().Configure(settings);
            var observer = ConfigureGroup(rig, movement, units, new float2[3], locked ? 1 : -1, reentry: true);
            var preOverlap = AddPairObserver(rig, units);
            uint commandBefore = rig.Manager.GetComponentData<UnitArrivalState>(units[2]).CommandVersion;
            int corrections = 0;
            int quarantine = 0;
            for (int tick = 0; tick < 30; tick++)
            {
                var before = System.Array.ConvertAll(units, rig.Position);
                rig.Step(units);
                observer.CompleteForTest();
                var result = movement.ExperimentalGroupFrame;
                var a = movement.ExperimentalGroupMemberFrame(0);
                var b = movement.ExperimentalGroupMemberFrame(1);
                if (variant == "stop-corrected" && tick == 0)
                {
                    Assert.That(a.Correction, Is.Not.EqualTo(float2.zero));
                    rig.Manager.SetComponentEnabled<UnitMoveTarget>(units[0], false);
                }
                if (tick == 0 && variant == "command")
                {
                    float2 position = rig.Position(units[2]);
                    rig.Manager.AddComponentData(units[2], new WorldRenderBounds
                    {
                        Value = new AABB { Center = new float3(position.x, 0, position.y), Extents = new float3(.25f) }
                    });
                    var selection = rig.TestWorld.GetOrCreateSystemManaged<UnitSelectionSystem>();
                    SelectAt(selection, position, false);
                    rig.Command(new float2(15, position.y));
                }
                if (tick == 1 && variant is "external" or "stale" or "identity")
                {
                    Assert.That(result.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Quarantined));
                    if (variant == "external") MoveGroupTestUnit(rig, units[2], rig.Position(units[2]) + new float2(.01f, 0));
                    if (variant == "stale") observer.Enabled = false;
                    if (variant == "identity")
                    {
                        rig.Manager.DestroyEntity(units[2]);
                        units[2] = AddCommanded(rig, new float2(3, 8.5f), new float2(14, 8.5f));
                        preOverlap.Units = units;
                    }
                }
                if (locked)
                {
                    Assert.That(b.Applied, Is.EqualTo(float2.zero));
                    Assert.That(rig.Position(units[1]), Is.EqualTo(new float2(1.5f, 5.5f)));
                }
                if (result.Recovery == UnitMovementSystem.GroupRecovery.Accepted)
                {
                    Assert.That(variant, Is.EqualTo("both").Or.EqualTo("locked").Or.EqualTo("command"));
                    Assert.That(corrections, Is.GreaterThan(1));
                    Assert.That(quarantine, Is.GreaterThan(1));
                    Assert.That(a.Input.Velocity, Is.EqualTo(float2.zero));
                    Assert.That(a.ObservedRestVelocity, Is.True);
                    if (variant == "command")
                        Assert.That(movement.ExperimentalGroupMemberFrame(2).CommandVersion, Is.Not.EqualTo(commandBefore));
                    Assert.That(movement.ExperimentalGroupMemberFrame(2).Applied, Is.Not.EqualTo(float2.zero));
                    Assert.That(result.Writes, Is.EqualTo(locked ? 2 : 3));
                    VerifyGroupFrame(movement, 3);
                    VerifyGroupOverlap(movement, 3);
                    TestContext.WriteLine($"reentry={result.Epoch} correctionTicks={corrections} quarantined={quarantine} bytes={UnitMovementSystem.ExperimentalGroupPayloadBytes(3)}");
                    return;
                }
                Assert.That(result.Writes, Is.Zero);
                Assert.That(preOverlap.Positions, Is.EqualTo(before));
                if (!a.Correction.Equals(float2.zero))
                {
                    corrections++;
                    if (locked) Assert.That(b.Correction, Is.EqualTo(float2.zero));
                    else Assert.That(b.Correction, Is.Not.EqualTo(float2.zero));
                }
                if (result.Recovery == UnitMovementSystem.GroupRecovery.Quarantined) quarantine++;
                if (variant == "stop-corrected" && tick > 0)
                {
                    Assert.That(result.Outcome, Is.EqualTo(GroupOutcome.UnsupportedOwner));
                    Assert.That(result.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Quarantined));
                    Assert.That(a.Correction, Is.EqualTo(float2.zero));
                    Assert.That(a.PostOverlap, Is.EqualTo(before[0]));
                }
                if (tick == 2 && variant == "stale") observer.Enabled = true;
                if ((variant is "external" or "identity" && tick == 2) || (variant == "stale" && tick == 3))
                {
                    var expected = variant == "external" ? GroupOutcome.ExternalDiscontinuity :
                        variant == "identity" ? GroupOutcome.StaleIdentity : GroupOutcome.StaleEpoch;
                    Assert.That(result.Outcome, Is.EqualTo(expected));
                    Assert.That(result.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Blocked));
                }
                TestContext.WriteLine($"epoch={result.Epoch} outcome={result.Outcome}/{result.Recovery} writes={result.Writes} corrections={a.Correction}/{b.Correction}");
                if (variant == "stop-corrected" && tick == 15) return;
                if (tick >= 4 && variant is "external" or "stale" or "identity")
                {
                    Assert.That(result.Recovery, Is.EqualTo(UnitMovementSystem.GroupRecovery.Blocked));
                    return;
                }
            }
            Assert.Fail($"No clean recovery observation: {movement.ExperimentalGroupFrame.Outcome}/{movement.ExperimentalGroupFrame.Recovery}.");
        }

        [Test]
        public void ExperimentalOrcaGroupOffAndIndependentWorlds()
        {
            for (int pass = 0; pass < 2; pass++)
            {
                using var rig = NewPairWorld(false, out var movement);
                var units = new Entity[3];
                for (int i = 0; i < 3; i++)
                    units[i] = AddCommanded(rig, new float2(3, 2 + i * 2), new float2(15, 2 + i * 2));
                rig.Step(units);
                Assert.That(movement.ExperimentalGroupAllocated, Is.False);
                Assert.That(movement.ExperimentalGroupFrame.Outcome, Is.EqualTo(GroupOutcome.Off));
                Assert.That(rig.Position(units[0]).x, Is.GreaterThan(3));
                var observer = ConfigureGroup(rig, movement, units, new[] { new float2(1, 0), new float2(1, 0), new float2(1, 0) });
                rig.Step(units);
                observer.CompleteForTest();
                Assert.That(movement.ExperimentalGroupFrame.Epoch, Is.EqualTo(1));
                Assert.That(movement.ExperimentalGroupFrame.Outcome, Is.EqualTo(GroupOutcome.Applied));
            }
        }

        private static ExperimentalGroupPostOverlapObserver ConfigureGroup(Simulation rig, UnitMovementSystem movement,
            Entity[] units, float2[] velocities, int locked = -1, int missing = -1, bool reentry = false)
        {
            var seeds = new UnitMovementSystem.GroupSeed[units.Length];
            for (int i = 0; i < units.Length; i++)
                seeds[units.Length - 1 - i] = new UnitMovementSystem.GroupSeed
                {
                    Entity = units[i], Velocity = velocities[i], Locked = i == locked, HasVelocity = i != missing
                };
            movement.ConfigureExperimentalGroup(seeds, reentry);
            var observer = rig.TestWorld.CreateSystemManaged<ExperimentalGroupPostOverlapObserver>();
            var group = rig.TestWorld.GetExistingSystemManaged<SimulationSystemGroup>();
            group.AddSystemToUpdateList(observer);
            group.SortSystems();
            return observer;
        }

        private static void CaptureRequests(Simulation rig, Entity[] units, long[] requests)
        {
            for (int i = 0; i < units.Length; i++)
            {
                long request = rig.State(units[i]).RequestId;
                if (request != 0) requests[i] = request;
            }
        }

        private static void MoveGroupTestUnit(Simulation rig, Entity entity, float2 position)
        {
            var transform = rig.Manager.GetComponentData<LocalTransform>(entity);
            transform.Position.xz = position;
            rig.Manager.SetComponentData(entity, transform);
        }

        private static double VerifyGroupFrame(UnitMovementSystem movement, int count)
        {
            var batch = movement.ExperimentalGroupFrame;
            double min = double.PositiveInfinity;
            Assert.That(batch.PairChecks, Is.EqualTo(count * (count - 1) / 2));
            for (int i = 0; i < count; i++)
            {
                var a = movement.ExperimentalGroupMemberFrame(i);
                Assert.That(a.Input.Epoch, Is.EqualTo(batch.Epoch));
                Assert.That(a.PostApply, Is.EqualTo(a.Input.Position + a.Candidate));
                for (int j = i + 1; j < count; j++)
                {
                    var b = movement.ExperimentalGroupMemberFrame(j);
                    Assert.That(b.Input.Id, Is.GreaterThan(a.Input.Id));
                    min = math.min(min, GroupReferenceDistance(a.Input.Position, b.Input.Position, a.PostApply, b.PostApply));
                }
            }
            Assert.That(batch.Minimum, Is.EqualTo(min).Within(1e-10));
            Assert.That(min, Is.GreaterThanOrEqualTo(.69998));
            TestContext.WriteLine($"epoch={batch.Epoch} count={count} outcome={batch.Outcome} applyMin={min:F9} writes={batch.Writes}");
            for (int i = 0; i < count; i++)
            {
                var a = movement.ExperimentalGroupMemberFrame(i);
                TestContext.WriteLine($"id={a.Input.Id} entity={a.Entity} spawn={a.SpawnGeneration} owner={a.Owner} cmd={a.CommandVersion}/{a.NavigationCommand} target={a.TargetVersion} slot={a.RouteSlot}/{a.RouteVersion} req={a.Request} grid={a.GridGeneration} history={a.VelocitySource} preferred={a.Input.PreferredVelocity} actual={a.ObservedVelocity} prediction={a.Input.Velocity} resolved={a.Resolved} start={a.Input.Position} candidate={a.Candidate} applied={a.Applied} end={a.PostApply} postOverlap={a.PostOverlap} correction={a.Correction} observation={a.ObservedEpoch} neighbors={a.NeighborCount} constraints={a.ConstraintCount} solver={a.SolverStatus}");
            }
            return min;
        }

        private static double VerifyGroupOverlap(UnitMovementSystem movement, int count)
        {
            double min = double.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                var a = movement.ExperimentalGroupMemberFrame(i);
                Assert.That(a.ObservedEpoch, Is.EqualTo(movement.ExperimentalGroupFrame.Epoch));
                for (int j = i + 1; j < count; j++)
                {
                    var b = movement.ExperimentalGroupMemberFrame(j);
                    min = math.min(min, GroupReferenceDistance(a.PostApply, b.PostApply, a.PostOverlap, b.PostOverlap));
                }
            }
            Assert.That(min, Is.GreaterThanOrEqualTo(.69998));
            return min;
        }

        private static double GroupReferenceDistance(float2 a, float2 b, float2 endA, float2 endB)
        {
            double x = (double)b.x - a.x, y = (double)b.y - a.y;
            double dx = ((double)endB.x - endA.x) - x, dy = ((double)endB.y - endA.y) - y;
            double lengthSquared = dx * dx + dy * dy;
            double t = lengthSquared == 0 ? 0 : System.Math.Max(0, System.Math.Min(1, -(x * dx + y * dy) / lengthSquared));
            x += t * dx;
            y += t * dy;
            return System.Math.Sqrt(x * x + y * y);
        }
    }
}
#endif
