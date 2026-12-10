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
        public void ExperimentalOrcaGroupRealCommandsAndRoutes()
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
            var observer = ConfigureGroup(rig, movement, units, velocity);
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
            float2 replacementStart = rig.Position(units[1]);
            // The test World has no renderer to refresh bounds after the unit moves.
            manager.SetComponentData(units[1], new WorldRenderBounds
            {
                Value = new AABB { Center = new float3(replacementStart.x, 0, replacementStart.y), Extents = new float3(.25f) }
            });
            ulong replacedCommand = rig.State(units[1]).Command;
            SelectAt(selection, replacementStart, false);
            rig.Command(new float2(2.5f, replacementStart.y));
            rig.Step(units);
            observer.CompleteForTest();
            Assert.That(rig.State(units[1]).Command, Is.Not.EqualTo(replacedCommand));
            Assert.That(movement.ExperimentalGroupFrame.Outcome, Is.EqualTo(GroupOutcome.UnsupportedOwner));
            Assert.That(movement.ExperimentalGroupFrame.Writes, Is.Zero);
            TestContext.WriteLine($"Following batches={accepted}; replacement={movement.ExperimentalGroupFrame.Outcome}");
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
            Entity[] units, float2[] velocities, int locked = -1, int missing = -1)
        {
            var seeds = new UnitMovementSystem.GroupSeed[units.Length];
            for (int i = 0; i < units.Length; i++)
                seeds[units.Length - 1 - i] = new UnitMovementSystem.GroupSeed
                {
                    Entity = units[i], Velocity = velocities[i], Locked = i == locked, HasVelocity = i != missing
                };
            movement.ConfigureExperimentalGroup(seeds);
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
