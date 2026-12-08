using System;
using System.Diagnostics;
using System.Threading;
using System.Collections;
using NUnit.Framework;
using Unity.Core;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
#if UNITY_EDITOR
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
#endif

namespace ProjectLegion.Gameplay.Tests
{
#if UNITY_EDITOR
    [DisableAutoCreation]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(UnitMovementSystem))]
    [UpdateBefore(typeof(UnitOverlapResolutionSystem))]
    internal partial class PrototypeMovementObserver : SystemBase
    {
        internal Entity[] Units;
        internal float2[] Positions;

        protected override void OnUpdate()
        {
            EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            for (int index = 0; index < Positions.Length; index++)
                if (EntityManager.Exists(Units[index]))
                    Positions[index] = EntityManager.GetComponentData<LocalTransform>(Units[index]).Position.xz;
        }
    }
#endif

    public sealed partial class RtsUnitNavigationTests
    {
#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator PrototypeSceneLoadsItsGridAndNavigatesABakedUnit()
        {
            var scene = EditorSceneManager.LoadSceneInPlayMode("Assets/Gameplay/Scenes/RtsPrototype.unity",
                new LoadSceneParameters(LoadSceneMode.Additive));
            var oldDelta = UnityEngine.Time.captureDeltaTime;
            try
            {
                UnityEngine.Time.captureDeltaTime = .05f;
                yield return null;
                var input = UnityEngine.GameObject.Find("RTS Camera Rig").GetComponentInChildren<RtsMoveCommandInput>();
                Assert.That(input, Is.Not.Null);
                var world = World.DefaultGameObjectInjectionWorld;
                var manager = world.EntityManager;
                var navigation = world.GetExistingSystemManaged<UnitNavigationSystem>();
                var spawner = world.GetExistingSystemManaged<UnitSpawnSystem>();
                Assert.That(navigation, Is.Not.Null);
                using var units = manager.CreateEntityQuery(typeof(UnitTag), typeof(UnitNavigationState), typeof(LocalTransform));
                for (int i = 0; i < 400 && !spawner.CanReset; i++) yield return null;
                Assert.That(spawner.CanReset, Is.True);
                Assert.That(spawner.RequestReset(100), Is.True);
                var authoring = UnityEngine.GameObject.Find("Single Layer Navigation Grid")
                    .GetComponent<NavigationGridAuthoring>();
                authoring.enabled = false;
                LogAssert.Expect(UnityEngine.LogType.Warning,
                    "Navigation grid unavailable. Check the grid reference and settings, then toggle Navigation off and on to retry.");
                input.SetFeature(4, true);
                yield return null;
                Assert.That(navigation.GridReady, Is.False);
                input.SetFeature(4, false);
                yield return null;
                authoring.enabled = true;
                input.SetFeature(4, true);
                for (int i = 0; i < 400 && (units.CalculateEntityCount() != 100 || navigation.Generation == 0); i++)
                    yield return null;
                Assert.That(units.CalculateEntityCount(), Is.EqualTo(100));
                Assert.That(navigation.GridReady, Is.True);
                Assert.That(navigation.Generation, Is.GreaterThan(0));
                Entity unit = Entity.Null;
                float closest = float.PositiveInfinity;
                using (var candidates = units.ToEntityArray(Unity.Collections.Allocator.Temp))
                    foreach (var candidate in candidates)
                    {
                        var position = manager.GetComponentData<LocalTransform>(candidate).Position.xz;
                        float score = math.distancesq(position, new float2(0, 15));
                        if (score >= closest) continue;
                        closest = score;
                        unit = candidate;
                    }
                Assert.That(unit, Is.Not.EqualTo(Entity.Null));
                manager.SetComponentEnabled<UnitSelected>(unit, true);
                var goal = new float2(.5f, .5f);
                world.GetExistingSystemManaged<UnitMoveCommandSystem>().IssueMove(goal);
                for (int frame = 0; frame < 600; frame++)
                {
                    yield return null;
                    var pose = manager.GetComponentData<LocalTransform>(unit).Position;
                    Assert.That(math.abs(pose.x) >= 7.85f || math.abs(pose.z - 5f) >= 1.35f, Is.True,
                        $"Unit entered the wall footprint at {pose}.");
                    if (manager.GetComponentData<UnitNavigationState>(unit).Status == NavigationMoveStatus.Arrived)
                        break;
                }
                Assert.That(manager.GetComponentData<UnitNavigationState>(unit).Status,
                    Is.EqualTo(NavigationMoveStatus.Arrived));
                Assert.That(manager.GetComponentData<LocalTransform>(unit).Position.xz, Is.EqualTo(goal));
            }
            finally
            {
                UnityEngine.Time.captureDeltaTime = oldDelta;
                SceneManager.UnloadSceneAsync(scene);
            }
            while (scene.isLoaded) yield return null;
        }
        [UnityTest]
        public IEnumerator PrototypeSixteenUnitsCrossLongWall()
        {
            var scene = EditorSceneManager.LoadSceneInPlayMode("Assets/Gameplay/Scenes/RtsPrototype.unity",
                new LoadSceneParameters(LoadSceneMode.Additive));
            float oldDelta = UnityEngine.Time.captureDeltaTime;
            const float delta = .05f;
            PrototypeMovementObserver observer = null;
            SimulationSystemGroup group = null;
            try
            {
                UnityEngine.Time.captureDeltaTime = delta;
                yield return null;
                var input = UnityEngine.GameObject.Find("RTS Camera Rig").GetComponentInChildren<RtsMoveCommandInput>();
                var world = World.DefaultGameObjectInjectionWorld;
                var manager = world.EntityManager;
                var spawner = world.GetExistingSystemManaged<UnitSpawnSystem>();
                var navigation = world.GetExistingSystemManaged<UnitNavigationSystem>();
                using var query = manager.CreateEntityQuery(typeof(UnitTag), typeof(UnitId), typeof(LocalTransform));
                for (int frame = 0; frame < 400 && !spawner.CanReset; frame++) yield return null;
                Assert.That(spawner.RequestReset(100), Is.True);
                input.SetFeature(4, true);
                for (int frame = 0; frame < 400 && (query.CalculateEntityCount() != 100 || !navigation.GridReady); frame++)
                    yield return null;
                Assert.That(query.CalculateEntityCount(), Is.EqualTo(100));
                Assert.That(navigation.GridReady, Is.True);

                Entity[] all;
                using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp))
                    all = entities.ToArray();
                Array.Sort(all, (a, b) => manager.GetComponentData<UnitId>(a).Value.CompareTo(manager.GetComponentData<UnitId>(b).Value));
                const int count = 16;
                input.ConfigureFormationHints(TestFormationHints(2000f));
                var last = new float2[count];
                var anchor = new float2[count];
                var idle = new int[count];
                var longest = new int[count];
                var original = new float2[count];
                var firstApply = new float2[count];
                var waiting = new int[count];
                var states = new UnitMovementState[count];
                var parkedBlocking = new bool[count];
                var spatialGrid = world.GetExistingSystemManaged<UnitSpatialGridSystem>();
                group = world.GetExistingSystemManaged<SimulationSystemGroup>();
                observer = world.CreateSystemManaged<PrototypeMovementObserver>();
                observer.Units = all;
                observer.Positions = firstApply;
                group.AddSystemToUpdateList(observer);
                group.SortSystems();
                int defaultArrived = 0;
                int releasedArrived = 0;
                int releasedRecovery = -1;
                for (int mode = -1; mode <= 6; mode++)
                {
                    input.ConfigureFormationHints(TestFormationHints(mode >= 5 ? 120f : 2000f));
                    if (mode == -1)
                        for (int index = count + 1; index < all.Length; index++) manager.DestroyEntity(all[index]);
                    var blocker = all[count];
                    var blockerStart = mode == 4 ? new float3(-8.5f, 0, 6.5f) : new float3(-30f, 0, 20f);
                    manager.SetComponentData(blocker, LocalTransform.FromPosition(blockerStart));
                    manager.SetComponentEnabled<UnitSelected>(blocker, false);
                    for (int feature = 0; feature < 4; feature++) input.SetFeature(feature, feature != mode);
                    for (int index = 0; index < count; index++)
                    {
                        var unit = all[index];
                        var start = new float2(-3.7f + index % 4 * .9f, 9.1f + index / 4 * .9f);
                        manager.SetComponentData(unit, LocalTransform.FromPosition(new float3(start.x, 0, start.y)));
                        manager.SetComponentEnabled<UnitSelected>(unit, true);
                        manager.SetComponentEnabled<UnitMoveTarget>(unit, false);
                        last[index] = anchor[index] = start;
                        idle[index] = longest[index] = waiting[index] = 0;
                        states[index] = UnitMovementState.Moving;
                        parkedBlocking[index] = false;
                    }
                    yield return null;
                    var commands = world.GetExistingSystemManaged<UnitMoveCommandSystem>();
                    long received = Stopwatch.GetTimestamp();
                    var goal = new float2(-2.3f, .5f);
                    commands.IssueMove(goal);
                    yield return null;
                    for (int frame = 0; frame < 400 && commands.PreparingFormation; frame++)
                    {
                        if (mode == 6) Thread.Sleep(16);
                        yield return null;
                    }
                    Assert.That(commands.PreparingFormation, Is.False);
                    if (mode == -1)
                    {
                        Assert.That(commands.LastFormationRemapped, Is.True);
                        AssertExperimentBMapping(manager, all, count, goal,
                            new[] {0,1,2,6,4,8,9,7,5,12,13,11,3,10,14,15});
                    }
                    double firstMovement = -1;
                    for (int index = 0; index < count; index++)
                        original[index] = manager.GetComponentData<UnitArrivalState>(all[index]).OriginalSlot;

                    float minimum = float.PositiveInfinity;
                    int arrived = 0;
                    int transitions = 0;
                    int retries = 0;
                    int arrivedBlocking = 0;
                    int maxWait = 0;
                    float minimumAfterMovement = float.PositiveInfinity;
                    var releasePositions = new float2[count];
                    var nearBlockerAtRelease = new bool[count];
                    int firstRecovery = -1;
                    const int releaseFrame = 200;
                    for (int frame = 0; frame < 1200; frame++)
                    {
                        if (mode == 4 && frame == releaseFrame)
                        {
                            for (int index = 0; index < count; index++)
                            {
                                releasePositions[index] = last[index];
                                nearBlockerAtRelease[index] = math.distance(last[index], blockerStart.xz) < 1.6f;
                            }
                            manager.SetComponentData(blocker, LocalTransform.FromPosition(new float3(-30f, 0, 20f)));
                        }
                        yield return null;
                        arrived = 0;
                        var beforeMove = spatialGrid.GetSnapshot();
                        if (frame % 5 == 0) beforeMove.Build.Complete();
                        for (int index = 0; index < count; index++)
                        {
                            var unit = all[index];
                            var pose = manager.GetComponentData<LocalTransform>(unit).Position.xz;
                            if (firstMovement < 0 && !pose.Equals(last[index]))
                                firstMovement = (Stopwatch.GetTimestamp() - received) * 1000d / Stopwatch.Frequency;
                            var nav = manager.GetComponentData<UnitNavigationState>(unit);
                            var progress = manager.GetComponentData<UnitMovementProgress>(unit);
                            var arrival = manager.GetComponentData<UnitArrivalState>(unit);
                            if (progress.State != states[index])
                            {
                                transitions++;
                                if (progress.State == UnitMovementState.Retrying) retries++;
                                states[index] = progress.State;
                            }
                            waiting[index] = progress.State == UnitMovementState.Waiting ? waiting[index] + 1 : 0;
                            maxWait = math.max(maxWait, waiting[index]);
                            if (mode == 4 && frame >= releaseFrame && firstRecovery < 0 && nearBlockerAtRelease[index] &&
                                math.distancesq(pose, releasePositions[index]) >= .04f)
                                firstRecovery = frame - releaseFrame;
                            if (nav.Status == NavigationMoveStatus.Arrived) arrived++;
                            else if (math.distancesq(pose, anchor[index]) > .01f)
                            {
                                anchor[index] = pose;
                                idle[index] = 0;
                            }
                            else
                                longest[index] = math.max(longest[index], ++idle[index]);
                            for (int other = 0; other < index; other++)
                            {
                                minimum = math.min(minimum, math.distance(pose, last[other]));
                                minimumAfterMovement = math.min(minimumAfterMovement,
                                    math.distance(firstApply[index], firstApply[other]));
                            }
                            Assert.That(math.abs(pose.x) >= 7.85f || math.abs(pose.y - 5f) >= 1.35f, Is.True);
                            Assert.That(arrival.OriginalSlot, Is.EqualTo(original[index]));
                            if (frame % 100 == 99 && nav.CanMove && (idle[index] >= 80 || index == count - 1))
                            {
                                var avoidance = manager.GetComponentData<UnitAvoidanceVelocity>(unit);
                                var correction = manager.GetComponentData<UnitOverlapCorrection>(unit);
                                float2 desired = LocalAvoidance.DesiredVelocity(nav.Steering - last[index], 4f, delta);
                                float2 proposed = (avoidance.Mode == AvoidanceMove.Steer ? avoidance.Velocity : desired) * delta;
                                float2 clipped = nav.Constraint.Clip(last[index], last[index] + proposed) - last[index];
                                TestContext.WriteLine($"WALL_TRACE off={mode} frame={frame} id={manager.GetComponentData<UnitId>(unit).Value} cmd={nav.Command} {nav.Status} route={nav.Slot}/{nav.SlotVersion} cursor={nav.Cursor} steer={nav.Steering} original={original[index]} final={nav.Destination} retryStep={progress.RetryStep} state={progress.State}/{progress.Reason} probes={progress.ProbeCount}/{progress.ProbeCandidates} pos={pose} distance={math.distance(pose, nav.Destination)} desired={desired} avoid={avoidance.Mode}/{avoidance.Velocity} predictedClip={clipped} correctionProposal={correction.Displacement} movementApplied={firstApply[index] - last[index]} overlapApplied={pose - firstApply[index]} net={pose - last[index]}");
                            }
                            if (frame % 5 == 0)
                            {
                                var plan = manager.GetComponentData<UnitAvoidanceVelocity>(unit);
                                float2 step = LocalAvoidance.DesiredVelocity(nav.Steering - last[index], 4f, delta) * delta;
                                if (plan.Mode == AvoidanceMove.Steer && progress.State != UnitMovementState.Waiting)
                                    step = plan.Velocity * delta;
                                Entity limiting = LimitingFormationNeighbor(beforeMove.Grid, unit, last[index], step);
                                bool blocked = nav.CanMove && limiting != Entity.Null &&
                                    manager.GetComponentData<UnitNavigationState>(limiting).Status == NavigationMoveStatus.Arrived &&
                                    math.distancesq(pose, last[index]) < .0025f;
                                if (blocked && !parkedBlocking[index]) arrivedBlocking++;
                                parkedBlocking[index] = blocked;
                            }
                            if (mode == -1 && frame >= 1194 && nav.CanMove)
                                TraceWallCandidates(world, unit, nav, progress, last[index], firstApply[index] - last[index], delta, frame);
                            last[index] = pose;
                        }
                    }
                    Assert.That(minimum, Is.GreaterThanOrEqualTo(.69999f));
                    Assert.That(minimumAfterMovement, Is.GreaterThanOrEqualTo(.69999f));
                    if (mode == -1)
                    {
                        defaultArrived = arrived;
                        for (int index = 0; index < count; index++)
                            Assert.That(last[index], Is.EqualTo(original[index]), $"Exact original slot {index}");
                    }
                    if (mode == 4)
                    {
                        releasedArrived = arrived;
                        releasedRecovery = firstRecovery;
                    }
                    TestContext.WriteLine(FormattableString.Invariant($"F1 16 mode={mode} remapped={commands.LastFormationRemapped} timeout={commands.LastFormationBudgetExpired} mappingMs={commands.LastMappingMilliseconds:F3} firstMs={firstMovement:F3} commandCpuMs={commands.LastAnalysisMainThreadMilliseconds:F3} schedulerCpuMs={commands.LastEstimateSchedulerMilliseconds:F3} collectCpuMs={commands.LastEstimateCollectionMilliseconds:F3} estimates={commands.LastEstimateSubmitted}/{commands.LastEstimateCompleted} blocking={arrivedBlocking}"));
                    int maxIdle = 0;
                    foreach (int frames in longest) maxIdle = math.max(maxIdle, frames);
                    TestContext.WriteLine(FormattableString.Invariant(
                        $"WALL_RESULT off={mode} arrived={arrived}/{count} minimum={minimum:F4} longestIdle={maxIdle * delta:F2} maxWaiting={maxWait * delta:F2} minimumAfterMovement={minimumAfterMovement:F4} transitions={transitions} retries={retries} recoverySeconds={(firstRecovery < 0 ? -1f : firstRecovery * delta):F2}"));
                }
                Assert.That(spawner.RequestReset(100), Is.True);
                for (int frame = 0; frame < 400 && query.CalculateEntityCount() != 100; frame++) yield return null;
                Assert.That(query.CalculateEntityCount(), Is.EqualTo(100));
                Assert.That(defaultArrived == count && releasedArrived == count && releasedRecovery >= 0, Is.True,
                    $"Long-wall completion: defaults {defaultArrived}/{count}, after release {releasedArrived}/{count}, first recovery frame {releasedRecovery}.");
            }
            finally
            {
                if (observer != null)
                {
                    group.RemoveSystemFromUpdateList(observer);
                    observer.World.DestroySystemManaged(observer);
                }
                UnityEngine.Time.captureDeltaTime = oldDelta;
                SceneManager.UnloadSceneAsync(scene);
            }
            while (scene.isLoaded) yield return null;
        }
        [UnityTest]
        public IEnumerator PrototypeHundredFormationComparesDiagnosticAndInteractiveBudgets()
        {
            var scene = EditorSceneManager.LoadSceneInPlayMode("Assets/Gameplay/Scenes/RtsPrototype.unity",
                new LoadSceneParameters(LoadSceneMode.Additive));
            float savedDelta = UnityEngine.Time.captureDeltaTime;
            try
            {
                UnityEngine.Time.captureDeltaTime = .05f;
                yield return null;
                var world = World.DefaultGameObjectInjectionWorld;
                var manager = world.EntityManager;
                var input = UnityEngine.GameObject.Find("RTS Camera Rig").GetComponentInChildren<RtsMoveCommandInput>();
                var spawn = world.GetExistingSystemManaged<UnitSpawnSystem>();
                var nav = world.GetExistingSystemManaged<UnitNavigationSystem>();
                var commands = world.GetExistingSystemManaged<UnitMoveCommandSystem>();
                using var query = manager.CreateEntityQuery(typeof(UnitTag), typeof(UnitId), typeof(LocalTransform));
                for (int i = 0; i < 400 && !spawn.CanReset; i++) yield return null;
                var goal = new float2(-2.3f, -12.5f);
                var expected = new[] {4,5,7,8,23,18,12,13,2,3,6,14,9,17,19,34,21,10,0,1,15,16,24,26,35,44,39,32,22,11,
                    25,33,27,36,38,47,56,30,31,20,28,29,37,46,55,65,52,53,42,43,45,54,48,64,59,67,62,51,40,41,
                    49,57,58,74,68,77,72,61,50,63,66,75,69,84,78,87,70,83,60,73,76,85,94,86,88,89,80,93,82,71,
                    79,95,96,97,98,99,90,91,92,81};
                foreach (var (budget, paced) in new[] {(2000f, false), (120f, false), (120f, true)})
                {
                    uint reset = spawn.Generation;
                    Assert.That(spawn.RequestReset(100), Is.True);
                    input.ConfigureFormationHints(TestFormationHints(budget));
                    input.SetFeature(4, true);
                    for(int i = 0; i < 400 && (spawn.Generation == reset || query.CalculateEntityCount() != 100 || !nav.GridReady); i++)
                        yield return null;
                    Assert.That(query.CalculateEntityCount(), Is.EqualTo(100));
                    Entity[] units;
                    using (var entities = query.ToEntityArray(Unity.Collections.Allocator.Temp)) units = entities.ToArray();
                    Array.Sort(units, (a, b) => manager.GetComponentData<UnitId>(a).Value.CompareTo(manager.GetComponentData<UnitId>(b).Value));
                    var initial = new float2[100];
                    for (int i = 0; i < units.Length; i++)
                    {
                        initial[i] = manager.GetComponentData<LocalTransform>(units[i]).Position.xz;
                        manager.SetComponentEnabled<UnitSelected>(units[i], true);
                    }
                    int fallbackBefore = commands.FormationFallbacks;
                    long begin = Stopwatch.GetTimestamp();
                    commands.IssueMove(goal);
                    yield return null;
                    for (int i = 0; i < 500 && commands.PreparingFormation; i++)
                    {
                        if (paced) Thread.Sleep(16);
                        yield return null;
                    }
                    Assert.That(commands.PreparingFormation, Is.False);
                    if (budget == 2000f) Assert.That(commands.LastFormationRemapped, Is.True);
                    if (commands.LastFormationRemapped)
                    {
                        AssertExperimentBMapping(manager, units, 100, goal, expected);
                    }
                    var positions = (float2[])initial.Clone();
                    var anchors = (float2[])initial.Clone();
                    var states = new UnitMovementState[100];
                    var stalls = new int[100];
                    var parked = new bool[100];
                    int waiting = 0, retrying = 0, longest = 0, blocking = 0;
                    var spatial = world.GetExistingSystemManaged<UnitSpatialGridSystem>();
                    int arrived = 0;
                    int exact = 0;
                    float minimum = float.PositiveInfinity;
                    double firstMs = -1;
                    for (int frame = 0; frame < 1200; frame++)
                    {
                        yield return null;
                        arrived = exact = 0;
                        var snapshot = spatial.GetSnapshot();
                        snapshot.Build.Complete();
                        for (int i = 0; i < units.Length; i++)
                        {
                            var unit = units[i];
                            float2 p = manager.GetComponentData<LocalTransform>(unit).Position.xz;
                            if (firstMs < 0 && !p.Equals(initial[i]))
                                firstMs = (Stopwatch.GetTimestamp() - begin) * 1000d / Stopwatch.Frequency;
                            for (int j = 0; j < i; j++) minimum = math.min(minimum, math.distance(p, positions[j]));
                            var state = manager.GetComponentData<UnitMovementProgress>(unit).State;
                            if (states[i] != state)
                            {
                                if (state == UnitMovementState.Waiting) waiting++;
                                if (state == UnitMovementState.Retrying) retrying++;
                                states[i] = state;
                            }
                            var currentNav = manager.GetComponentData<UnitNavigationState>(unit);
                            if (currentNav.CanMove)
                            {
                                if (math.distancesq(p, anchors[i]) > .01f)
                                {
                                    anchors[i] = p;
                                    stalls[i] = 0;
                                }
                                else longest = math.max(longest, ++stalls[i]);
                            }
                            if (frame % 5 == 0)
                            {
                                var planned = manager.GetComponentData<UnitAvoidanceVelocity>(unit);
                                float2 step = LocalAvoidance.DesiredVelocity(currentNav.Steering - positions[i], 4f, .05f) * .05f;
                                if (planned.Mode == AvoidanceMove.Steer && state != UnitMovementState.Waiting)
                                    step = planned.Velocity * .05f;
                                Entity blocker = LimitingFormationNeighbor(snapshot.Grid, unit, positions[i], step);
                                bool settled = currentNav.CanMove && blocker != Entity.Null &&
                                    manager.GetComponentData<UnitNavigationState>(blocker).Status == NavigationMoveStatus.Arrived &&
                                    math.distancesq(p, positions[i]) < .0025f;
                                if (settled && !parked[i]) blocking++;
                                parked[i] = settled;
                            }
                            positions[i] = p;
                            if (currentNav.Status == NavigationMoveStatus.Arrived)
                            {
                                arrived++;
                                if (p.Equals(manager.GetComponentData<UnitArrivalState>(unit).OriginalSlot)) exact++;
                            }
                            Assert.That(math.abs(p.x) >= 7.85f || math.abs(p.y - 5f) >= 1.35f, Is.True);
                        }
                    }
                    Assert.That(minimum, Is.GreaterThanOrEqualTo(.69998f));
                    TestContext.WriteLine(FormattableString.Invariant(
                        $"F1_HUNDRED budget={budget} paced={paced} remapped={commands.LastFormationRemapped} estimates={commands.LastEstimateSubmitted}/{commands.LastEstimateCompleted} mappingMs={commands.LastMappingMilliseconds:F3} firstMs={firstMs:F3} submitCpuMs={commands.LastAnalysisMainThreadMilliseconds:F3} schedulerCpuMs={commands.LastEstimateSchedulerMilliseconds:F3} collectCpuMs={commands.LastEstimateCollectionMilliseconds:F3} timeout={commands.LastFormationBudgetExpired} fallbacks={commands.FormationFallbacks-fallbackBefore} arrived={arrived} exact={exact} min={minimum:F6} longest={longest*.05f:F2} waiting={waiting} retrying={retrying} blocking={blocking}"));
                }
            }
            finally
            {
                UnityEngine.Time.captureDeltaTime = savedDelta;
                SceneManager.UnloadSceneAsync(scene);
            }
            while (scene.isLoaded) yield return null;
        }

        private static Entity LimitingFormationNeighbor(SpatialGrid grid, Entity entity, float2 position, float2 step)
        {
            double fraction = 1d;
            Entity blocker = Entity.Null;
            if (!grid.TryQuery(position, .7f + 2f * math.length(step), entity, out var candidates)) return blocker;
            while (candidates.MoveNext(out var candidate))
            {
                double2 separation = (double2)position - candidate.PositionXZ;
                double distance = math.length(separation);
                if (distance == 0d) continue;
                double approach = -math.dot(separation, (double2)step) / distance;
                if (approach <= 0d) continue;
                double allowed = math.max(0d, distance - .7f) / (2d * approach);
                if (allowed >= fraction) continue;
                fraction = allowed;
                blocker = candidate.Entity;
            }
            return blocker;
        }

        private static void AssertExperimentBMapping(EntityManager manager, Entity[] units, int count, float2 goal, int[] expected)
        {
            double2 sum = default;
            for (int i = 0; i < count; i++)
                sum += (double2)manager.GetComponentData<LocalTransform>(units[i]).Position.xz;
            var formation = new RectangularFormation(count, goal, goal - (float2)(sum / count), .9f);
            for (int i = 0; i < count; i++)
                Assert.That(math.distance(manager.GetComponentData<UnitArrivalState>(units[i]).OriginalSlot,
                    formation.GetSlot(expected[i])), Is.LessThan(.0001f), $"B mapping recipient {i + 1}");
        }

        private static void TraceWallCandidates(World world, Entity unit, UnitNavigationState nav,
            UnitMovementProgress progress, float2 position, float2 movement, float dt, int frame)
        {
            var manager = world.EntityManager;
            var snapshot = world.GetExistingSystemManaged<UnitSpatialGridSystem>().GetSnapshot();
            snapshot.Build.Complete();
            var grid = snapshot.Grid;
            var graph = UnityEngine.GameObject.Find("Single Layer Navigation Grid").GetComponent<NavigationGridAuthoring>().Grid;
            float radius = world.GetExistingSystemManaged<UnitMovementSystem>().CollisionRadius;
            float diameter = 2f * radius;
            float speed = manager.GetComponentData<UnitStats>(unit).MovementSpeed;
            float2 offset = nav.Steering - position;
            float length = math.min(math.length(offset), speed * dt);
            float2 forward = math.normalizesafe(offset);
            float2 side = new float2(forward.y, -forward.x);
            float2[] headings = new float2[9];
            headings[0] = forward;
            headings[1] = math.normalizesafe(forward + .85f * side);
            headings[2] = math.normalizesafe(forward - .85f * side);
            headings[3] = side;
            headings[4] = -side;
            headings[5] = new float2(math.sign(forward.x), 0f);
            headings[6] = new float2(0f, math.sign(forward.y));
            int count = 7;
            float2 away = default;
            float closestDistanceSq = float.PositiveInfinity;
            if (grid.TryQuery(position, diameter + length, unit, out var contacts))
            {
                while (contacts.MoveNext(out var contact))
                {
                    float2 separation = position - contact.PositionXZ;
                    float distanceSq = math.lengthsq(separation);
                    if (distanceSq > 0f && distanceSq < closestDistanceSq && math.dot(separation, forward) < 0f)
                    {
                        closestDistanceSq = distanceSq;
                        away = separation;
                    }
                }
            }
            if (closestDistanceSq < float.PositiveInfinity)
            {
                away = math.normalize(away);
                float2 tangent = new float2(away.y, -away.x);
                if (math.dot(tangent, forward) < 0f) tangent = -tangent;
                headings[count++] = math.normalize(tangent + .1f * away);
                headings[count++] = math.normalize(-tangent + .1f * away);
            }
            var id = manager.GetComponentData<UnitId>(unit).Value;
            for (int i = 0; i < count; i++)
            {
                float2 step = headings[i]*length;
                float2 occupancy = grid.LimitUnitDisplacement(unit, position, step, diameter);
                float2 accepted = nav.Constraint.Clip(position, position + occupancy)-position;
                float2 geometry = nav.Constraint.Clip(position, position + step)-position;
                var closest = Entity.Null;
                float2 relative = default;
                double fraction = 1d;
                if (grid.TryQuery(position, diameter + 2f * length, unit, out var neighbors))
                    while (neighbors.MoveNext(out var other))
                    {
                        double2 sep = (double2)position - other.PositionXZ;
                        double dist = math.length(sep);
                        double dot = dist > 0 ? -math.dot(sep,(double2)step)/dist : 0d;
                        if (dot <= 0d) continue;
                        double candidate = math.max(0d,dist - diameter)/(2d * dot);
                        if (candidate >= fraction) continue;
                        fraction = candidate;
                        closest = other.Entity;
                        relative = other.PositionXZ - position;
                    }
                bool local = nav.Constraint.Allows(position,position + step);
                bool terrain = graph.TryWorldToCell(position,out var from) && graph.TryWorldToCell(position + step, out var to) &&
                    NavigationMovementConstraint.Create(graph, from, to).Allows(position,position + step);
                ulong blocker = closest != Entity.Null ? manager.GetComponentData<UnitId>(closest).Value : 0;
                float minimum = length * StuckDetectionSettings.Default.ProgressFraction;
                string reason = math.lengthsq(step) == 0f ? "NoDirection" :
                    math.length(occupancy) < minimum ? "UnitOccupancy" :
                    math.length(accepted) < minimum ? terrain ? "WaypointCorridor" : "NavigationGeometry" :
                    math.lengthsq(movement) == 0f ? progress.State == UnitMovementState.Waiting ? "WaitingState" : "MovementApply" :
                    "Available";
                TestContext.WriteLine($"DEAD_DIAG frame={frame} id={id} entity={unit.Index}/{unit.Version} nav={nav.Status} state={progress.State}/{progress.Reason} probe={progress.ProbeCount} i={i} pos={position} steer={nav.Steering} corridor={nav.Constraint.MinCell}/{nav.Constraint.MaxCell} step={step} occupancy={occupancy} local={local} terrain={terrain} geomStep={geometry} accepted={accepted} actual={movement} replayStage={reason} blocker={blocker} blockerEntity={closest.Index}/{closest.Version} relative={relative} radius={radius} blockerRadius={radius}");
            }
        }
#endif

        private static FormationNavigationHints TestFormationHints(float milliseconds) => new FormationNavigationHints
        {
            Enabled = true,
            CrossLineZ = 5f,
            LeftExit = new float2(-8.5f, 5f),
            RightExit = new float2(9.5f, 5f),
            InteractiveBudgetMilliseconds = milliseconds
        };

        [Test]
        public void FormationEstimateTimeoutAppliesWholeOriginalMapping()
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), true);
            rig.Commands.ConfigureFormation(TestFormationHints(.0001f));
            var first = rig.Add(new float2(5.5f, 10.5f));
            var second = rig.Add(new float2(6.5f, 10.5f));
            var goal = new float2(6f, 2.5f);
            rig.Command(goal);
            rig.Until(() => !rig.Commands.PreparingFormation &&
                rig.Manager.IsComponentEnabled<UnitMoveTarget>(first));
            Assert.That(rig.Commands.LastFormationRemapped, Is.False);
            Assert.That(rig.Commands.FormationFallbacks, Is.EqualTo(1));
            Assert.That(rig.Commands.LastEstimateSubmitted, Is.Zero);
            Assert.That(rig.Commands.LastFormationBudgetExpired, Is.True);
            var formation = new RectangularFormation(2, goal, goal - new float2(6, 10.5f), .9f);
            Assert.That(rig.Target(first), Is.EqualTo(formation.GetSlot(1)));
            Assert.That(rig.Target(second), Is.EqualTo(formation.GetSlot(0)));
        }

        [Test]
        public void FormationToggleCancelsPreparingWithoutPublishingTargets()
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), true);
            rig.Commands.ConfigureFormation(TestFormationHints(2000f));
            var first = rig.Add(new float2(5.5f, 10.5f));
            rig.Add(new float2(6.5f, 10.5f));
            rig.Command(new float2(6f, 2.5f));
            rig.Step();
            Assert.That(rig.Commands.PreparingFormation, Is.True);
            rig.Navigation.Configure(false, null);
            rig.Step();
            Assert.That(rig.Commands.PreparingFormation, Is.False);
            Assert.That(rig.Manager.IsComponentEnabled<UnitMoveTarget>(first), Is.False);
        }

        [Test]
        public void FormationReplacementCancelsPendingEstimates()
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), true);
            rig.Commands.ConfigureFormation(TestFormationHints(2000f));
            var first = rig.Add(new float2(5.5f, 10.5f));
            rig.Add(new float2(6.5f, 10.5f));
            rig.Command(new float2(6f, 2.5f));
            rig.Step();
            rig.Step();
            Assert.That(rig.Commands.PreparingFormation, Is.True);
            rig.Command(new float2(8f, 12.5f));
            rig.Until(() => rig.Manager.IsComponentEnabled<UnitMoveTarget>(first));
            Assert.That(rig.State(first).Command, Is.EqualTo(2ul));
            Assert.That(rig.Target(first).y, Is.GreaterThan(10f));
        }

        [Test]
        public void FormationDestroyCancelsAnalysisAndRestoresOriginalSlots()
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), true);
            rig.Commands.ConfigureFormation(TestFormationHints(2000f));
            var first = rig.Add(new float2(5.5f, 10.5f));
            var second = rig.Add(new float2(6.5f, 10.5f));
            rig.Command(new float2(6f, 2.5f));
            rig.Step();
            rig.Step();
            Assert.That(rig.Commands.PreparingFormation, Is.True);
            rig.Manager.DestroyEntity(second);
            rig.Until(() => rig.Manager.IsComponentEnabled<UnitMoveTarget>(first));
            Assert.That(rig.Commands.LastFormationRemapped, Is.False);
            Assert.That(rig.Commands.FormationFallbacks, Is.EqualTo(1));
        }

        [Test]
        public void FormationResetCancelsAnalysisAndLeavesNewUnitsIdle()
        {
            using var rig = new Simulation(OpenGrid(24, 24, (_, _) => true), true);
            rig.Commands.ConfigureFormation(TestFormationHints(2000f));
            var first = rig.Add(new float2(5.5f, 10.5f));
            var second = rig.Add(new float2(6.5f, 10.5f));
            var prefab = rig.Add(new float2(12.5f));
            rig.Manager.AddComponent<PrototypeUnit>(first);
            rig.Manager.AddComponent<PrototypeUnit>(second);
            rig.Manager.AddComponent<Prefab>(prefab);
            rig.Manager.SetComponentEnabled<UnitSelected>(prefab, false);
            var source = rig.Manager.CreateEntity(typeof(PrototypeSpawnSource));
            rig.Manager.SetComponentData(source, new PrototypeSpawnSource
            {
                Request = new UnitSpawnRequest { Prefab = prefab, Origin = new float3(12.5f, 0, 12.5f), Spacing = .9f }
            });
            rig.Command(new float2(6f, 2.5f));
            rig.Step();
            rig.Step();
            Assert.That(rig.Commands.PreparingFormation, Is.True);
            Assert.That(rig.Spawn.RequestReset(100), Is.True);
            rig.Step();
            Assert.That(rig.Commands.PreparingFormation, Is.False);
            Assert.That(rig.Manager.Exists(first), Is.False);
            Assert.That(rig.Navigation.PendingCount, Is.Zero);
            Assert.That(rig.Navigation.Following, Is.Zero);
        }

        [Test]
        public void FormationHintsLeaveDirectAssignmentUnchanged()
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), false);
            rig.Commands.ConfigureFormation(TestFormationHints(120f));
            var first = rig.Add(new float2(5.5f, 10.5f));
            var second = rig.Add(new float2(6.5f, 10.5f));
            var goal = new float2(6f, 2.5f);
            rig.Command(goal);
            rig.Step();
            var original = new RectangularFormation(2, goal, goal - new float2(6, 10.5f), .9f);
            Assert.That(rig.Commands.PreparingFormation, Is.False);
            Assert.That(rig.Commands.LastEstimateSubmitted, Is.Zero);
            Assert.That(rig.Target(first), Is.EqualTo(original.GetSlot(1)));
            Assert.That(rig.Target(second), Is.EqualTo(original.GetSlot(0)));
        }

        [Test]
        public void CorridorAllowsLateralMotionAndRejectsIllegalCornerAndWall()
        {
            using var grid = OpenGrid(4, 4, (x, z) => x != 1 || z != 0);
            var diagonal = NavigationMovementConstraint.Create(grid, new int2(0, 0), new int2(1, 1));
            Assert.That(diagonal.Allows(new float2(.5f), new float2(1.5f)), Is.False);
            Assert.That(diagonal.Allows(new float2(.5f), new float2(.22f, 1.5f)), Is.True);
            var edge = NavigationMovementConstraint.Create(grid, new int2(0, 0), new int2(0, 1));
            Assert.That(edge.Allows(new float2(.5f), new float2(.8f, 1.45f)), Is.True);
            float2 clipped = edge.Clip(new float2(.5f), new float2(1.8f, .5f));
            Assert.That(clipped.x, Is.LessThan(1f));
            Assert.That(clipped.x, Is.GreaterThan(.5f));
        }

        [Test]
        public void LocalCorridorAllowsConnectedSideCellAndRejectsBlockedStrip()
        {
            using var grid = OpenGrid(6, 6, (x, z) => x != 2 || z != 1);
            var from = new int2(2, 2);
            var to = new int2(3, 2);
            var tight = NavigationMovementConstraint.Create(grid, from, to);
            var local = NavigationMovementConstraint.CreateLocal(grid, from, to);
            var start = new float2(2.55f, 2.75f);
            var side = new float2(2.55f, 3.35f);
            Assert.That(tight.Allows(start, side), Is.False);
            Assert.That(local.Allows(start, side), Is.True);
            Assert.That(local.Allows(side, new float2(3.4f, 2.9f)), Is.True);
            Assert.That(local.Allows(start, new float2(2.55f, 1.35f)), Is.False);
        }

        [Test]
        public void NavigationProbeChoosesSafeSideStepOverFirstClippedDirection()
        {
            using var graph = OpenGrid(8, 8, (_, _) => true);
            using var entries = new Unity.Collections.NativeParallelMultiHashMap<int2, SpatialGridEntry>(
                1, Unity.Collections.Allocator.Temp);
            var unit = new Entity { Index = 1, Version = 1 };
            float2 position = new float2(3.5f);
            var blocker = new SpatialGridEntry { Entity = new Entity { Index = 2, Version = 1 },
                PositionXZ = new float2(4.25f, 3.5f) };
            Assert.That(SpatialGrid.TryGetCell(blocker.PositionXZ, 1f, out var cell), Is.True);
            entries.Add(cell, blocker);
            var grid = new SpatialGrid(entries.AsReadOnly(), 1f);
            var corridor = NavigationMovementConstraint.CreateLocal(graph, new int2(3), new int2(4, 3));
            float2 direct = corridor.LimitStep(grid, unit, position, new float2(.2f, 0f), .7f);
            Assert.That(math.length(direct), Is.InRange(.02f, .03f));
            Assert.That(StuckProbe.TryNavigationStep(grid, unit, position, new float2(4.5f, 3.5f), .2f,
                .7f, .1f, corridor, out var selected), Is.True);
            Assert.That(math.length(selected), Is.GreaterThan(.15f));
            Assert.That(corridor.Allows(position, position + selected), Is.True);
            Assert.That(math.distance(position + selected, blocker.PositionXZ), Is.GreaterThanOrEqualTo(.7f));
        }

        [Test]
        public void WaitingAtClearExactSlotCanCompleteWithoutMoving()
        {
            using var rig = new Simulation(OpenGrid(8, 8, (_, _) => true), true, sortSystems: true);
            var goal = new float2(3.5f);
            var unit = rig.Add(goal);
            rig.Command(goal);
            rig.Until(() => rig.State(unit).Count > 0);
            Assert.That(rig.Manager.IsComponentEnabled<UnitMoveTarget>(unit), Is.True);
            var progress = rig.Manager.GetComponentData<UnitMovementProgress>(unit);
            progress.State = UnitMovementState.Waiting;
            progress.Reason = UnitBlockReason.ArrivalHold;
            progress.NextProbe = double.MaxValue;
            rig.Manager.SetComponentData(unit, progress);
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.Arrived, unit);
            Assert.That(rig.Position(unit), Is.EqualTo(goal));
        }

        [Test]
        public void SingleUnitTracksLegalSegmentsAndCompletesOnlyAtPreciseDestination()
        {
            using var rig = new Simulation(OpenGrid(12, 12, (x, z) => x != 5 || z >= 8), true);
            var from = new float2(2.3f, 3.7f);
            var destination = new float2(9.1f, 3.8f);
            var entity = rig.Add(from);
            rig.Command(destination);
            float largestZ = 0;
            int previousCursor = 0;
            rig.Until(() =>
            {
                var nav = rig.State(entity);
                if (nav.Status == NavigationMoveStatus.Following)
                {
                    Assert.That(rig.Target(entity), Is.EqualTo(destination));
                    Assert.That(rig.Manager.IsComponentEnabled<UnitMoveTarget>(entity), Is.True);
                    Assert.That(nav.Cursor, Is.GreaterThanOrEqualTo(previousCursor));
                    previousCursor = nav.Cursor;
                }
                largestZ = math.max(largestZ, rig.Position(entity).y);
                return nav.Status == NavigationMoveStatus.Arrived;
            }, entity);
            Assert.That(rig.Position(entity), Is.EqualTo(destination));
            Assert.That(largestZ, Is.GreaterThan(8));
            Assert.That(rig.Navigation.Submitted, Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OffCenterAttachmentValidatesTheActualDiagonal(bool approachesFromBlockedSide)
        {
            var grid = OpenGrid(2, 2, (x, z) => x != 1 || z != 0);
            for (int direction = 4; direction < 8; direction++)
                if (NavigationGrid.Offset(direction).Equals(new int2(1)))
                    grid.ConnectDirected(int2.zero, direction);

            using var rig = new Simulation(grid, true);
            float2 start = approachesFromBlockedSide ? new float2(.9f, .1f) : new float2(.1f, .9f);
            var unit = rig.Add(start);
            var goal = new float2(1.5f);
            rig.Command(goal);
            var expected = approachesFromBlockedSide ? NavigationMoveStatus.AttachmentFailed : NavigationMoveStatus.Arrived;
            rig.Until(() => rig.State(unit).Status == expected, unit);
            Assert.That(rig.Position(unit), Is.EqualTo(approachesFromBlockedSide ? start : goal));
        }

        [Test]
        public void BlockedStartFailsAttachmentWithoutMoving()
        {
            using var rig = new Simulation(OpenGrid(8, 8, (x, _) => x != 2), true);
            float2 start = new float2(2.9f, 3.1f);
            var unit = rig.Add(start);
            rig.Command(new float2(6.25f, 3.25f));
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.AttachmentFailed);
            Assert.That(rig.Navigation.Submitted, Is.Zero);
            Assert.That(rig.Position(unit), Is.EqualTo(start));
        }

        [TestCase(3.5f, 3.5f)]
        [TestCase(3.6f, 3.4f)]
        public void NavigationProtectsOccupiedFinalSlotWithOptionalSystemsDisabled(float x, float z)
        {
            using var rig = new Simulation(OpenGrid(8, 8, (_, _) => true), true);
            float2 goal = new float2(x, z);
            var unit = rig.Add(new float2(1.25f, 3.5f));
            var blocker = rig.Add(goal);
            rig.Manager.SetComponentEnabled<UnitSelected>(blocker, false);
            rig.Command(goal);
            rig.Until(() =>
            {
                Assert.That(rig.Position(unit), Is.Not.EqualTo(goal));
                return rig.State(unit).Status == NavigationMoveStatus.FinalApproach;
            }, unit);
            for (int i = 0; i < 50; i++)
            {
                rig.Step(unit);
                Assert.That(rig.Position(unit), Is.Not.EqualTo(goal));
            }
            Assert.That(rig.Position(unit), Is.Not.EqualTo(goal));
            Assert.That(rig.Manager.IsComponentEnabled<UnitMoveTarget>(unit), Is.True);
            rig.Manager.DestroyEntity(blocker);
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.Arrived, unit);
            Assert.That(rig.Position(unit), Is.EqualTo(goal));
        }

        [TestCase(1f / 60f, false)]
        [TestCase(1f / 30f, true)]
        [TestCase(.1f, false)]
        public void NavigationSweepPreservesSpacingAfterBothApplyStages(float delta, bool offCenter)
        {
            for (int mask = 0; mask < 8; mask++)
            {
                using var rig = new Simulation(OpenGrid(10, 10, (_, _) => true), true);
                rig.ConfigureOccupancyOptions(mask, delta);
                float2 goal = offCenter ? new float2(4.65f, 3.34f) : new float2(4.5f, 3.5f);
                var unit = rig.Add(new float2(2.5f, 3.5f));
                var blocker = rig.Add(goal);
                rig.Manager.SetComponentEnabled<UnitSelected>(blocker, false);
                rig.ApplyCheckpoint = () =>
                    Assert.That(math.distance(rig.Position(unit), rig.Position(blocker)), Is.GreaterThanOrEqualTo(.69999f),
                        $"mask={mask}, dt={delta}");
                rig.Command(goal);
                int frames = (int)math.ceil(3f / delta);
                for (int frame = 0; frame < frames; frame++)
                {
                    rig.Step(unit);
                    if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
                }
                Assert.That(rig.Navigation.Submitted, Is.Positive);
                Assert.That(rig.Position(unit).x, Is.GreaterThan(2.5f));
                rig.ApplyCheckpoint = null;
                rig.Manager.DestroyEntity(blocker);
                rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.Arrived, unit);
                Assert.That(rig.Position(unit), Is.EqualTo(rig.Target(unit)));
            }
        }

        [Test]
        public void SortedSimulationRecoversFromWaitingThroughRetrying()
        {
            using var rig = new Simulation(OpenGrid(10, 10, (_, _) => true), true, sortSystems: true);
            rig.AssertNavigationSystemOrder();
            var settings = ArrivalManagementSettings.Default;
            settings.OccupancySeconds = 20f;
            rig.Arrival.Configure(settings);
            float2 goal = new float2(4.9f, 3.5f);
            var unit = rig.Add(new float2(1.25f, 3.5f));
            var blocker = rig.Add(goal);
            rig.Manager.SetComponentEnabled<UnitSelected>(blocker, false);
            rig.Command(goal);
            rig.Until(() => rig.Manager.GetComponentData<UnitMovementProgress>(unit).State == UnitMovementState.Waiting, unit);
            Assert.That(rig.State(unit).Status, Is.EqualTo(NavigationMoveStatus.FinalApproach));
            rig.Manager.DestroyEntity(blocker);
            // Keep the first successful retry from consuming the entire remaining distance.
            rig.Manager.SetComponentData(unit, new UnitStats { MovementSpeed = .5f });
            rig.Until(() => rig.Manager.GetComponentData<UnitMovementProgress>(unit).State == UnitMovementState.Retrying, unit);
            rig.Manager.SetComponentData(unit, new UnitStats { MovementSpeed = 5f });
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.Arrived, unit);
            Assert.That(rig.Position(unit), Is.EqualTo(goal));
        }

        [Test]
        public void SortedSimulationReservesAlternativeAndReplacesItsRoute()
        {
            using var rig = new Simulation(OpenGrid(14, 14, (_, _) => true), true, sortSystems: true);
            float2 goal = new float2(6.5f, 6.5f);
            var unit = rig.Add(new float2(2.5f, 6.5f));
            var blocker = rig.Add(goal);
            rig.Manager.SetComponentEnabled<UnitSelected>(blocker, false);
            rig.Command(goal);
            rig.Until(() => rig.Manager.GetComponentData<UnitArrivalState>(unit).AlternativeIndex != 0, unit);
            float2 alternative = rig.Target(unit);
            uint oldVersion = rig.State(unit).TargetVersion;
            Assert.That(alternative, Is.Not.EqualTo(goal));
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.Arrived, unit);
            Assert.That(rig.State(unit).TargetVersion, Is.GreaterThan(oldVersion));
            Assert.That(rig.Position(unit), Is.EqualTo(alternative));
            Assert.That(rig.Manager.GetComponentData<UnitArrivalState>(unit).Status, Is.EqualTo(ArrivalStatus.AlternativeCompleted));
        }

        [TestCase(NavigationMoveStatus.Invalidated)]
        [TestCase(NavigationMoveStatus.Unreachable)]
        [TestCase(NavigationMoveStatus.InvalidEndpoint)]
        [TestCase(NavigationMoveStatus.CapacityExceeded)]
        public void SortedSimulationReleasesFailedAlternative(object failure)
        {
            using var rig = new Simulation(OpenGrid(14, 14, (_, _) => true), true, sortSystems: true);
            float2 goal = new float2(6.5f, 6.5f);
            var unit = rig.Add(new float2(2.5f, 6.5f));
            var blocker = rig.Add(goal);
            rig.Manager.SetComponentEnabled<UnitSelected>(blocker, false);
            rig.Command(goal);
            rig.Until(() => rig.Manager.GetComponentData<UnitArrivalState>(unit).AlternativeIndex != 0, unit);
            float2 alternative = rig.Target(unit);
            rig.Step(unit);
            var nav = rig.State(unit);
            Assert.That(nav.Destination, Is.EqualTo(alternative));
            // Inject the terminal result at the navigation/arrival boundary.
            nav.Count = 0;
            nav.RequestId = 0;
            nav.Status = (NavigationMoveStatus)failure;
            rig.Manager.SetComponentData(unit, nav);
            rig.Until(() => rig.Manager.GetComponentData<UnitArrivalState>(unit).AlternativeIndex == 0);
            var arrival = rig.Manager.GetComponentData<UnitArrivalState>(unit);
            Assert.That(arrival.FailedCandidates, Is.Not.Zero);
            Assert.That(rig.Target(unit), Is.EqualTo(goal));
            rig.Manager.DestroyEntity(blocker);
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.Arrived, unit);
        }

        [Test]
        public void ReplacementInvalidEndpointAndUnreachableNeverMoveDirectly()
        {
            using var rig = new Simulation(OpenGrid(12, 12, (x, _) => x != 5), true);
            var entity = rig.Add(new float2(2.5f, 3.5f));
            rig.Command(new float2(9.5f, 3.5f));
            rig.Step();
            rig.Command(new float2(2.25f, 1.75f));
            rig.Until(() => rig.State(entity).Status == NavigationMoveStatus.Arrived, entity);
            Assert.That(rig.Position(entity), Is.EqualTo(new float2(2.25f, 1.75f)));
            rig.Command(new float2(9.5f, 3.5f));
            rig.Until(() => rig.State(entity).Status == NavigationMoveStatus.Unreachable, entity);
            int submitted = rig.Navigation.Submitted;
            for (int step = 0; step < 45; step++) rig.Step();
            Assert.That(rig.Navigation.Submitted, Is.EqualTo(submitted));
            rig.Command(new float2(5.5f, 3.5f));
            rig.Until(() => rig.State(entity).Status == NavigationMoveStatus.InvalidEndpoint, entity);
            Assert.That(rig.Position(entity), Is.EqualTo(new float2(2.25f, 1.75f)));
        }

        [Test]
        public void DisableCancelsTargetsAndDestroyedUnitsReleaseOwners()
        {
            using var rig = new Simulation(OpenGrid(20, 20, (_, _) => true), true);
            var entity = rig.Add(new float2(2.5f, 2.5f));
            rig.Command(new float2(18.5f, 18.5f));
            rig.Until(() => rig.State(entity).Status == NavigationMoveStatus.Following);
            rig.Navigation.Configure(false, null);
            rig.Step();
            Assert.That(rig.Manager.IsComponentEnabled<UnitMoveTarget>(entity), Is.False);
            Assert.That(rig.State(entity).Active, Is.False);
            rig.Command(new float2(3.5f, 2.5f));
            rig.Until(() => !rig.Manager.IsComponentEnabled<UnitMoveTarget>(entity));
            Assert.That(rig.Position(entity), Is.EqualTo(new float2(3.5f, 2.5f)));
            rig.Navigation.Configure(true, rig.Grid);
            rig.Command(new float2(18.5f, 18.5f));
            rig.Step();
            rig.Manager.DestroyEntity(entity);
            rig.Until(() => rig.Navigation.PendingCount == 0);
        }

        [Test]
        public void OverlapAndAvoidanceCannotPushThroughTheBlockedBoundary()
        {
            using var rig = new Simulation(OpenGrid(8, 8, (x, _) => x != 3), true, true);
            var moving = rig.Add(new float2(2.91f, 2.5f));
            var stationary = rig.Add(new float2(2.50f, 2.5f));
            rig.Manager.SetComponentEnabled<UnitSelected>(stationary, false);
            rig.Command(new float2(2.5f, 6.5f));
            rig.Until(() => rig.State(moving).Status == NavigationMoveStatus.Arrived, moving);
            Assert.That(rig.Position(moving), Is.EqualTo(new float2(2.5f, 6.5f)));
            Assert.That(rig.Position(stationary), Is.EqualTo(new float2(2.5f, 2.5f)));
        }

        [Test]
        public void ResetRejectsInFlightResultsAndReusesRouteStorage()
        {
            using var rig = new Simulation(OpenGrid(24, 24, (_, _) => true), true);
            var oldUnit = rig.Add(new float2(2.5f));
            var prefab = rig.Add(new float2(2.5f));
            rig.Manager.AddComponent<Prefab>(prefab);
            rig.Manager.SetComponentEnabled<UnitSelected>(prefab, false);
            rig.Manager.AddComponent<PrototypeUnit>(oldUnit);
            var owner = rig.Manager.CreateEntity(typeof(PrototypeSpawnSource));
            rig.Manager.SetComponentData(owner, new PrototypeSpawnSource
            {
                Request = new UnitSpawnRequest { Prefab = prefab, Origin = new float3(12.5f, 0, 12.5f), Spacing = .9f }
            });
            for (uint generation = 1; generation <= 3; generation++)
            {
                rig.Command(new float2(20.5f));
                rig.Step();
                Assert.That(rig.Navigation.PendingCount, Is.GreaterThan(0));
                long bytes = rig.Navigation.RouteBytes;
                Assert.That(rig.Spawn.RequestReset(100), Is.True);
                rig.Step();
                Assert.That(rig.Spawn.Generation, Is.EqualTo(generation));
                Assert.That(rig.Manager.Exists(oldUnit), Is.False);
                Assert.That(rig.Navigation.PendingCount, Is.Zero);
                Assert.That(rig.Navigation.RouteBytes, Is.EqualTo(bytes));
                Assert.That(rig.Navigation.Following, Is.Zero);
                oldUnit = rig.Add(new float2(2.5f));
                rig.Manager.AddComponent<PrototypeUnit>(oldUnit);
            }
            // Leave a request outstanding for the using scope to dispose the world.
            rig.Command(new float2(20.5f));
            rig.Step();
            Assert.That(rig.Navigation.PendingCount, Is.GreaterThan(0));
        }

        [Test]
        public void FullRouteStoreAdmitsOldestWaiterAndReusesSlotVersion()
        {
            using var rig = new Simulation(OpenGrid(48, 48, (_, _) => true), true);
            var units = new Entity[131];
            for (int i = 0; i < units.Length; i++)
            {
                var position = new float2(5.5f + i % 12, 25.5f + i / 12);
                units[i] = rig.Add(position);
                rig.Manager.SetComponentData(units[i], new UnitStats { MovementSpeed = 0f });
            }
            rig.Command(new float2(24.5f, 12.5f));
            rig.Until(() => rig.Navigation.Following == 128);
            int waitingCount = 0;
            Entity[] waiting = new Entity[3];
            Entity released = Entity.Null;
            UnitNavigationState releasedState = default;
            foreach (var unit in units)
            {
                var state = rig.State(unit);
                if (state.Status == NavigationMoveStatus.Backpressure)
                    waiting[waitingCount++] = unit;
                else if (state.Slot == 0)
                {
                    released = unit;
                    releasedState = state;
                }
            }
            Assert.That(waitingCount, Is.EqualTo(3));
            Assert.That(released, Is.Not.EqualTo(Entity.Null));
            Array.Sort(waiting, (left, right) => rig.State(left).QueueOrder.CompareTo(rig.State(right).QueueOrder));
            rig.Manager.DestroyEntity(released);
            rig.Until(() => rig.State(waiting[0]).Count > 0);
            Assert.That(rig.State(waiting[0]).Slot, Is.EqualTo(releasedState.Slot));
            Assert.That(rig.State(waiting[0]).SlotVersion, Is.GreaterThan(releasedState.SlotVersion));
            rig.Until(() => rig.State(waiting[1]).Status == NavigationMoveStatus.CapacityExceeded &&
                rig.State(waiting[2]).Status == NavigationMoveStatus.CapacityExceeded);
            Assert.That(rig.Navigation.Submitted, Is.EqualTo(129));
        }

        [Test]
        public void ExpiredInFlightRequestCannotPublishAfterReplacement()
        {
            using var rig = new Simulation(OpenGrid(24, 24, (_, _) => true), true);
            float2 start = new float2(2.5f);
            var unit = rig.Add(start);
            rig.Command(new float2(20.5f));
            rig.Step();
            var nav = rig.State(unit);
            Assert.That(nav.RequestId, Is.Positive);
            nav.RetrySince = -10;
            rig.Manager.SetComponentData(unit, nav);
            rig.Step(unit);
            Assert.That(rig.State(unit).Status, Is.EqualTo(NavigationMoveStatus.CapacityExceeded));
            Assert.That(rig.Navigation.PendingCount, Is.Zero);
            Assert.That(rig.Position(unit), Is.EqualTo(start));

            float2 replacement = new float2(6.25f, 2.5f);
            rig.Command(replacement);
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.Arrived, unit);
            Assert.That(rig.Position(unit), Is.EqualTo(replacement));
        }

        [Test]
        public void SchedulerReturnsShortResultBeforeEarlierSegmentedResult()
        {
            using var grid = OpenGrid(8192, 1, (_, _) => true);
            using var scheduler = new NavigationPathScheduler(2, 4 * 1024 * 1024, 4, 4, 300);
            scheduler.SetGrid(grid);
            Assert.That(scheduler.Submit(int2.zero, new int2(8191, 0), out var longRequest),
                Is.EqualTo(NavigationSubmit.Accepted));
            scheduler.Tick(1, 0, 0);
            var timer = Stopwatch.StartNew();
            while (scheduler.ResultBlocksUsed == 0 && timer.Elapsed.TotalSeconds < 8)
            {
                scheduler.Tick(0, 2, 1);
                Thread.Sleep(1);
            }
            Assert.That(scheduler.ResultBlocksUsed, Is.Positive);
            Assert.That(scheduler.Submit(int2.zero, int2.zero, out var shortRequest),
                Is.EqualTo(NavigationSubmit.Accepted));
            scheduler.Tick(1, 0, 0);
            NavigationScheduledResult result = default;
            bool received = false;
            while (!received && timer.Elapsed.TotalSeconds < 8)
            {
                scheduler.Tick(0, 2, 1);
                received = scheduler.TryTake(out result);
                if (!received) Thread.Sleep(1);
            }
            Assert.That(received, Is.True);
            Assert.That(result.Handle.Request, Is.EqualTo(shortRequest));
            Assert.That(scheduler.Release(result.Handle), Is.True);
            Assert.That(scheduler.Cancel(longRequest), Is.True);
            Assert.That(scheduler.ResultBlocksUsed, Is.Zero);
        }

        [Test]
        public void FormationRecipientsRetainSharedClickIdentity()
        {
            using var rig = new Simulation(OpenGrid(12, 12, (_, _) => true), true);
            var left = rig.Add(new float2(2.5f, 2.5f));
            var right = rig.Add(new float2(4.5f, 2.5f));
            var click = new float3(6.25f, 0.75f, 7.25f);
            rig.Command(click, 1.2f);
            rig.Step();
            var first = rig.State(left);
            var second = rig.State(right);
            Assert.That(first.Command, Is.Positive);
            Assert.That(second.Command, Is.EqualTo(first.Command));
            Assert.That(first.CommandClick, Is.EqualTo(click));
            Assert.That(second.CommandClick, Is.EqualTo(click));
            Assert.That(first.HasHeightHint && second.HasHeightHint, Is.True);
            Assert.That(first.FormationSpacing, Is.EqualTo(1.2f));
            Assert.That(second.FormationForward, Is.EqualTo(first.FormationForward));
            Assert.That(rig.Target(left), Is.Not.EqualTo(rig.Target(right)));
        }

        [Test]
        public void OversizedPathReportsCapacityRatherThanPublishingAPrefix()
        {
            using var rig = new Simulation(OpenGrid(600, 1, (_, _) => true), true);
            var unit = rig.Add(new float2(.5f));
            rig.Command(new float2(590.5f, .5f));
            rig.Until(() => rig.State(unit).Status == NavigationMoveStatus.CapacityExceeded, unit);
            Assert.That(rig.Position(unit), Is.EqualTo(new float2(.5f)));
            Assert.That(rig.State(unit).Count, Is.Zero);
        }

        [TestCase(1)]
        [TestCase(10)]
        [TestCase(100)]
        public void FormationArrivesAndRecordsRequestCosts(int count)
        {
            using var baseline = new Simulation(OpenGrid(48, 36, (_, _) => true), false);
            using var rig = new Simulation(OpenGrid(48, 36, (x, z) => z != 16 || x < 16 || x > 30), true);
            var units = new Entity[count];
            for (int i = 0; i < count; i++)
            {
                float2 position = new float2(13.5f + (i % 10) * 1.1f, 26.5f + (i / 10) * .8f);
                units[i] = rig.Add(position);
                baseline.Add(position);
            }
            float2 target = new float2(26.5f, 7.5f);
            for (int i = 0; i < 4; i++)
            {
                rig.Step();
                baseline.Step();
            }
            rig.ClearTimings();
            baseline.ClearTimings();
            rig.Command(target);
            baseline.Command(target);
            bool sawBackpressure = false;
            for (int i = 0; i < 80; i++)
            {
                rig.Step();
                baseline.Step();
                sawBackpressure |= rig.Navigation.Backpressure != 0;
                if (rig.Navigation.PendingCount > 0) Thread.Sleep(1);
            }
            double direct = baseline.TotalStepMs / 80;
            double navigated = rig.TotalStepMs / 80;
            double directMovement = baseline.MovementStepMs / 80;
            double navigationMovement = rig.MovementStepMs / 80;
            if (count == 100) Assert.That(sawBackpressure, Is.True);
            rig.Until(() => rig.Navigation.Arrived == count, units);
            foreach (var entity in units)
            {
                Assert.That(rig.Position(entity), Is.EqualTo(rig.Target(entity)));
                Assert.That(rig.State(entity).Status, Is.EqualTo(NavigationMoveStatus.Arrived));
            }
            var latency = new long[256];
            int completed = rig.Navigation.CopyLatencies(latency);
            Array.Sort(latency, 0, completed);
            Assert.That(completed, Is.EqualTo(count));
            double mean = 0;
            for (int i = 0; i < completed; i++) mean += latency[i] * 1000d / Stopwatch.Frequency;
            double p95 = latency[(int)Math.Ceiling(completed * .95) - 1] * 1000d / Stopwatch.Frequency;
            TestContext.WriteLine(FormattableString.Invariant(
                $"NAVIGATION,{count},{rig.Navigation.Submitted},{mean / completed:F3},{p95:F3},{rig.Navigation.RouteBytes},{direct:F3},{navigated:F3},{directMovement:F3},{navigationMovement:F3}"));
        }

        private static NavigationGrid OpenGrid(int width, int depth, Func<int, int, bool> walkable)
        {
            var grid = new NavigationGrid(new int2(width, depth), float2.zero, 1f);
            for (int z = 0; z < depth; z++)
            for (int x = 0; x < width; x++)
            {
                var cell = new int2(x, z);
                grid.SetNode(cell, 0, 1, walkable(x, z) ? (byte)3 : (byte)1);
                if (!walkable(x, z)) continue;
                for (int direction = 0; direction < 4; direction++)
                {
                    var next = cell + NavigationGrid.Offset(direction);
                    if (grid.Contains(next) && walkable(next.x, next.y)) grid.ConnectDirected(cell, direction);
                }
            }
            return grid;
        }

        private sealed class Simulation : IDisposable
        {
            private readonly World _world = new World("Navigation movement");
            internal World TestWorld => _world;
            private readonly UnitMoveCommandSystem _commands;
            private readonly UnitSpatialGridSystem _spatial;
            private readonly UnitMovementSystem _movement;
            private readonly UnitOverlapResolutionSystem _overlap;
            private readonly SimulationSystemGroup _group;
            internal readonly UnitArrivalSystem Arrival;
            private readonly float2[] _traceBefore = new float2[128];
            private int _id;
            private double _time;
            private float _delta = 1f / 30f;
            private UnitArrivalSystem _occupancyArrival;
            internal Action ApplyCheckpoint;
            internal readonly UnitNavigationSystem Navigation;
            internal readonly UnitSpawnSystem Spawn;
            internal readonly NavigationGrid Grid;
            internal EntityManager Manager => _world.EntityManager;
            internal double TotalStepMs { get; private set; }
            internal double MovementStepMs { get; private set; }

            internal Simulation(NavigationGrid grid, bool enabled, bool local = false, bool sortSystems = false)
            {
                Grid = grid;
                _commands = _world.GetOrCreateSystemManaged<UnitMoveCommandSystem>();
                _spatial = _world.GetOrCreateSystemManaged<UnitSpatialGridSystem>();
                _movement = _world.GetOrCreateSystemManaged<UnitMovementSystem>();
                _overlap = _world.GetOrCreateSystemManaged<UnitOverlapResolutionSystem>();
                Navigation = _world.GetOrCreateSystemManaged<UnitNavigationSystem>();
                Spawn = _world.GetOrCreateSystemManaged<UnitSpawnSystem>();
                Navigation.Configure(enabled, enabled ? grid : null);
                var avoidance = LocalAvoidanceSettings.Default;
                avoidance.EnableLocalAvoidance = local;
                _movement.ConfigureAvoidance(avoidance);
                var overlap = OverlapResolutionSettings.Default;
                overlap.EnableOverlapResolution = local;
                _overlap.Configure(overlap);
                if (sortSystems)
                {
                    _group = _world.GetOrCreateSystemManaged<SimulationSystemGroup>();
                    Arrival = _world.GetOrCreateSystemManaged<UnitArrivalSystem>();
                    _group.AddSystemToUpdateList(_movement);
                    _group.AddSystemToUpdateList(_world.GetOrCreateSystemManaged<UnitStuckDetectionSystem>());
                    _group.AddSystemToUpdateList(_overlap);
                    _group.AddSystemToUpdateList(_world.GetOrCreateSystemManaged<UnitWaitingProbeSystem>());
                    _group.AddSystemToUpdateList(Arrival);
                    _group.AddSystemToUpdateList(_spatial);
                    _group.AddSystemToUpdateList(Navigation);
                    _group.AddSystemToUpdateList(_commands);
                    _group.AddSystemToUpdateList(Spawn);
                    _group.AddSystemToUpdateList(_world.GetOrCreateSystemManaged<TransformSystemGroup>());
                    _group.SortSystems();
                }
            }

            internal Entity Add(float2 position)
            {
                Entity unit = Manager.CreateEntity(typeof(UnitTag), typeof(UnitSelected), typeof(UnitId),
                    typeof(UnitStats), typeof(UnitMoveTarget), typeof(UnitNavigationState), typeof(UnitMovementProgress),
                    typeof(UnitArrivalState), typeof(UnitAvoidanceVelocity), typeof(LocalTransform), typeof(UnitOverlapCorrection));
                Manager.SetComponentData(unit, new UnitId { Value = (ulong)++_id });
                Manager.SetComponentData(unit, new UnitStats { MovementSpeed = 5 });
                Manager.SetComponentEnabled<UnitSelected>(unit, true);
                Manager.SetComponentEnabled<UnitMoveTarget>(unit, false);
                Manager.SetComponentData(unit, LocalTransform.FromPosition(new float3(position.x, 0, position.y)));
                return unit;
            }

            internal void Command(float2 target) => _commands.IssueMove(target);
            internal void Command(float3 click, float spacing) => _commands.IssueMove(click, spacing);
            internal UnitMoveCommandSystem Commands => _commands;
            internal UnitNavigationState State(Entity unit) => Manager.GetComponentData<UnitNavigationState>(unit);
            internal float2 Position(Entity unit) => Manager.GetComponentData<LocalTransform>(unit).Position.xz;
            internal float2 Target(Entity unit) => Manager.GetComponentData<UnitMoveTarget>(unit).DestinationXZ;
            internal void ConfigureOccupancyOptions(int mask, float delta)
            {
                _delta = delta;
                var movement = LocalAvoidanceSettings.Default;
                movement.EnableLocalAvoidance = (mask & 1) != 0;
                _movement.ConfigureAvoidance(movement);
                var overlap = OverlapResolutionSettings.Default;
                overlap.EnableOverlapResolution = (mask & 2) != 0;
                _overlap.Configure(overlap);
                _occupancyArrival = _world.GetOrCreateSystemManaged<UnitArrivalSystem>();
                var arrival = ArrivalManagementSettings.Default;
                arrival.EnableArrivalManagement = (mask & 4) != 0;
                _occupancyArrival.Configure(arrival);
            }

            internal void AssertNavigationSystemOrder()
            {
                using var order = _group.GetAllSystems();
                var spine = new[]
                {
                    Spawn.SystemHandle, _commands.SystemHandle, Navigation.SystemHandle, Arrival.SystemHandle,
                    _world.GetExistingSystemManaged<UnitWaitingProbeSystem>().SystemHandle, _movement.SystemHandle,
                    _overlap.SystemHandle, _world.GetExistingSystemManaged<UnitStuckDetectionSystem>().SystemHandle
                };
                int next = 0;
                for (int i = 0; i < order.Length && next < spine.Length; i++)
                    if (order[i].Equals(spine[next]))
                        next++;
                Assert.That(next, Is.EqualTo(spine.Length), "The sorted SimulationSystemGroup must respect the navigation update order.");
            }

            internal void ClearTimings() => TotalStepMs = MovementStepMs = 0;

            internal void Step(params Entity[] trace)
            {
                var timer = Stopwatch.StartNew();
                _world.SetTime(new TimeData(_time += _delta, _delta));
                if (_group != null)
                {
                    _group.Update();
                    Manager.CompleteDependencyBeforeRO<LocalTransform>();
                    // A sorted group can also apply overlap corrections, so check every sampled pose.
                    foreach (Entity unit in trace)
                        Assert.That(Grid.TryWorldToCell(Position(unit), out var cell) &&
                            Grid.AsReadOnly().IsWalkable(cell), Is.True);
                    return;
                }
                Spawn.Update();
                _commands.Update();
                Navigation.Update();
                _spatial.Update();
                _occupancyArrival?.Update();
                for (int i = 0; i < trace.Length; i++)
                    _traceBefore[i] = Position(trace[i]);
                long movementStart = Stopwatch.GetTimestamp();
                _movement.Update();
                Manager.CompleteDependencyBeforeRO<LocalTransform>();
                MovementStepMs += (Stopwatch.GetTimestamp() - movementStart) * 1000d / Stopwatch.Frequency;
                VerifyTrace(trace);
                ApplyCheckpoint?.Invoke();
                _overlap.Update();
                Manager.CompleteDependencyBeforeRO<LocalTransform>();
                TotalStepMs += timer.Elapsed.TotalMilliseconds;
                VerifyTrace(trace);
                ApplyCheckpoint?.Invoke();
            }

            private void VerifyTrace(Entity[] trace)
            {
                for (int i = 0; i < trace.Length; i++)
                {
                    var unit = trace[i];
                    var position = Position(unit);
                    Assert.That(Grid.TryWorldToCell(position, out var cell) && Grid.AsReadOnly().IsWalkable(cell), Is.True);
                    var nav = State(unit);
                    if (nav.CanMove) Assert.That(nav.Constraint.Allows(_traceBefore[i], position), Is.True);
                    else Assert.That(position, Is.EqualTo(_traceBefore[i]));
                    _traceBefore[i] = position;
                }
            }

            internal void Until(Func<bool> done, params Entity[] trace)
            {
                for (int i = 0; i < 1400; i++)
                {
                    Step(trace);
                    if (done()) return;
                    if (Navigation.PendingCount > 0) Thread.Sleep(1);
                }
                Assert.Fail($"Navigation did not complete: following={Navigation.Following}, arrived={Navigation.Arrived}, " +
                    $"invalid={Navigation.InvalidEndpoints}, unreachable={Navigation.Unreachable}, submitted={Navigation.Submitted}.");
            }

            public void Dispose()
            {
                _world.Dispose();
                Grid.Dispose();
            }
        }
    }
}
