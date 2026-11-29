using NUnit.Framework;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed class RtsFinalApproachRecoveryTests
    {
        [Test]
        public void FinalApproachIsDisabledInNewWorld()
        {
            using var world = new World(nameof(FinalApproachIsDisabledInNewWorld));
            Assert.That(world.GetOrCreateSystemManaged<UnitNavigationRecoverySystem>().FinalApproachEnabled, Is.False);
        }

        [TestCase(false, LocalDetourOutcome.Found)]
        [TestCase(true, LocalDetourOutcome.NoReattach)]
        public void FinalApproachSearchUsesExistingBudget(bool ring, object expectedOutcome)
        {
            using var graph = new NavigationGrid(new int2(14, 14), float2.zero, 1);
            for (int z = 0; z < graph.Size.y; z++)
            for (int x = 0; x < graph.Size.x; x++)
            {
                var cell = new int2(x, z);
                graph.SetNode(cell, 0, 1, 3);
                for (int direction = 0; direction < 8; direction++)
                    if (graph.Contains(cell + NavigationGrid.Offset(direction)))
                        graph.ConnectDirected(cell, direction);
            }

            using var world = new World(nameof(FinalApproachSearchUsesExistingBudget));
            var spatial = world.GetOrCreateSystemManaged<UnitSpatialGridSystem>();
            using var workspace = new NavigationLocalDetourSearch.Workspace();
            float2 start = new float2(4.35f, 5.5f);
            float2 goal = new float2(6.25f, 5.5f);
            if (ring)
            {
                start = new float2(5.43f, 5.43f);
                goal = new float2(6.75f, 5.43f);
                AddBlocker(world.EntityManager, new float2(4.78f, 4.78f));
                AddBlocker(world.EntityManager, new float2(6.08f, 4.78f));
                AddBlocker(world.EntityManager, new float2(6.08f, 6.08f));
                AddBlocker(world.EntityManager, new float2(4.78f, 6.08f));
            }
            else
                AddBlocker(world.EntityManager, new float2(5.3f, 5.5f));

            spatial.Update();
            var constraint = NavigationMovementConstraint.CreateLocal(graph, new int2(5, 5), new int2(6, 5));
            workspace.Schedule(graph, spatial.GetSnapshot(), Entity.Null, start, .7f,
                default(FixedList128Bytes<int2>), goal, true,
                NavigationRecoveryGoal.FinalApproachHandoff, constraint);
            var result = workspace.Collect();
            Assert.That(result.Outcome, Is.EqualTo(expectedOutcome));
            Assert.That(result.Expanded, Is.InRange(1, NavigationLocalDetourSearch.ExpansionLimit));
            if (result.Outcome == LocalDetourOutcome.Found)
            {
                Assert.That(result.Path.Length, Is.InRange(1, NavigationLocalDetourSearch.PathLimit));
                Assert.That(result.Path[result.Path.Length - 1], Is.Not.EqualTo(goal));
            }
        }

        private static void AddBlocker(EntityManager manager, float2 p)
        {
            Entity entity = manager.CreateEntity(typeof(UnitTag), typeof(LocalTransform));
            manager.SetComponentData(entity, LocalTransform.FromPosition(new float3(p.x, 0, p.y)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ArrivalObservesOriginalSlotWhileRecoveryHoldsSteering(bool sustained)
        {
            using var world = new World(nameof(ArrivalObservesOriginalSlotWhileRecoveryHoldsSteering));
            using var graph = new NavigationGrid(new int2(14, 14), float2.zero, 1);
            var em = world.EntityManager;
            var group = world.GetOrCreateSystemManaged<SimulationSystemGroup>();
            var spatial = world.GetOrCreateSystemManaged<UnitSpatialGridSystem>();
            var arrival = world.GetOrCreateSystemManaged<UnitArrivalSystem>();
            var navigation = world.GetOrCreateSystemManaged<UnitNavigationSystem>();
            navigation.Configure(true, graph);
            group.AddSystemToUpdateList(arrival);
            group.AddSystemToUpdateList(spatial);
            group.SortSystems();

            float2 goal = new float2(6.25f, 5.5f);
            var unit = em.CreateEntity(typeof(UnitTag), typeof(UnitId), typeof(UnitMoveTarget), typeof(UnitStats),
                typeof(LocalTransform), typeof(UnitArrivalState), typeof(UnitMovementProgress), typeof(UnitNavigationState));
            em.SetComponentData(unit, LocalTransform.FromPosition(new float3(5, 0, 5.5f)));
            em.SetComponentData(unit, new UnitStats { MovementSpeed = 4 });
            em.SetComponentData(unit, new UnitMoveTarget { DestinationXZ = goal });
            em.SetComponentData(unit, new UnitArrivalState
            {
                OriginalSlot = goal, CommandVersion = 1, Spacing = .9f, FormationForward = new float2(1, 0)
            });
            em.SetComponentData(unit, new UnitNavigationState
            {
                Status = NavigationMoveStatus.FinalApproach, Active = true, Destination = goal,
                Recovery = new UnitNavigationRecoveryState { Phase = NavigationRecoveryPhase.Detour }
            });
            var blocker = em.CreateEntity(typeof(UnitTag), typeof(LocalTransform));
            em.SetComponentData(blocker, LocalTransform.FromPosition(new float3(goal.x, 0, goal.y)));
            bool observedOccupied = false;
            for (int frame = 1; frame <= 40; frame++)
            {
                if (!sustained && frame == 8)
                    em.DestroyEntity(blocker);
                world.SetTime(new TimeData(frame * .05, .05f));
                group.Update();
                var state = em.GetComponentData<UnitArrivalState>(unit);
                observedOccupied |= state.Status == ArrivalStatus.TemporarilyOccupied;
            }

            var final = em.GetComponentData<UnitArrivalState>(unit);
            Assert.That(observedOccupied, Is.True);
            Assert.That(final.OriginalSlot, Is.EqualTo(goal));
            Assert.That(final.AlternativeIndex > 0, Is.EqualTo(sustained));
            Assert.That(em.GetComponentData<UnitMoveTarget>(unit).DestinationXZ.Equals(goal), Is.EqualTo(!sustained));
        }
    }
}
