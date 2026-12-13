using System;
using System.IO;
using System.Linq;
using ProjectLegion.Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ProjectLegion.Frontier.Tests
{
    [InitializeOnLoad]
    internal static class FrontierSession
    {
        private const string Key = "Frontier.Navigation.Run";
        private static string Folder => SessionState.GetString(Key, "");
        private static Entity[] _units;
        private static int _index = -1, _count, _submitted, _started, _found, _retries;
        private static int _wall, _routes;
        private static float _begin, _next, _minimumGap;
        private static int _badRoutes, _inside, _waiting, _rejected;
        private static ulong _command;
        private static Bounds _building;
        private static readonly string[] Cases = { "N1", "N2", "N3", "N4", "Open", "NoRoom" };

        static FrontierSession()
        {
            EditorApplication.update += Sample;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredEditMode)
                {
                    SessionState.EraseString(Key);
                    _index = -1;
                }
            };
        }

        [MenuItem("PROJECTLEGION/Frontier Outpost/Run navigation fixtures")]
        private static void Start()
        {
            var scene = SceneManager.GetActiveScene();
            if (EditorApplication.isPlayingOrWillChangePlaymode || scene.isDirty ||
                scene.path != "Assets/Game/Scenes/FrontierOutpost.unity") return;
            string path = Path.GetFullPath("../.utmp/V01Play/" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(path);
            SessionState.SetString(Key, path);
            EditorApplication.EnterPlaymode();
        }

        private static void Setup(EntityManager em, World world)
        {
            _badRoutes = _inside = 0;
            _command = 0;
            _minimumGap = float.PositiveInfinity;
            _building = GameObject.Find("Barracks").GetComponent<BoxCollider>().bounds;
            var target = new float2(13, 8);
            _count = 12;
            if (_index == 1) { _count = 4; target = new float2(2, 10); }
            if (_index == 2) { _count = 2; target = new float2(56.5f, 42.5f); }
            if (_index == 3) target = new float2(16, 12);
            if (_index == 4) target = new float2(3, 9);
            if (_index == 5) target = new float2(-9, 5);
            // Reset the fixture only between commands. No movement state is edited during measurement.
            for (int i = 0; i < _units.Length; i++)
            {
                Entity e = _units[i];
                var t = em.GetComponentData<LocalTransform>(e);
                float2 pos = new float2(2 + (i % 4 - 1.5f) * 1.65f, -3 + (i / 4 - 1) * 1.65f);
                if (_index == 1)
                    pos = i < 4 ? new float2(2 + (i % 2 - .5f) * 1.65f, -3 + i / 2 * 1.65f)
                        : new float2(2 + (i - 7.5f) * .98f, 2);
                if (_index == 2)
                    pos = i < 2 ? new float2(50 + i, 37 - i)
                        : new float2(57.8f - (i - 2) * .7f, 37.5f + (i - 2) * .7f);
                t.Position = new float3(pos.x, 0, pos.y);
                em.SetComponentData(e, t);
                em.SetComponentEnabled<UnitSelected>(e, i < _count);
                em.SetComponentEnabled<UnitMoveTarget>(e, false);
                em.SetComponentData(e, default(UnitNavigationState));
                em.SetComponentData(e, default(UnitMovementProgress));
                em.SetComponentData(e, default(UnitArrivalState));
            }
            var nav = world.GetExistingSystemManaged<UnitNavigationSystem>();
            var recovery = world.GetExistingSystemManaged<UnitNavigationRecoverySystem>();
            _wall = nav.WallSearches;
            _routes = nav.WallRoutes;
            _submitted = nav.Submitted;
            _started = recovery.SearchesStarted;
            _found = recovery.SearchesFound;
            _retries = recovery.RetryCount;
            world.GetExistingSystemManaged<UnitMoveCommandSystem>().IssueMove(target, 1.65f);
            _begin = Time.time;
            _next = .25f;
        }

        private static void Sample()
        {
            if (!EditorApplication.isPlaying || Time.time < 1 || Folder.Length == 0) return;
            try
            {
                var world = World.DefaultGameObjectInjectionWorld;
                var em = world.EntityManager;
                var nav = world.GetExistingSystemManaged<UnitNavigationSystem>();
                var recovery = world.GetExistingSystemManaged<UnitNavigationRecoverySystem>();
                if (_index < 0)
                {
                    using var q = em.CreateEntityQuery(typeof(UnitTag));
                    if (q.CalculateEntityCount() != 12 || !nav.GridReady)
                    {
                        if (Time.time > 12) throw new Exception("Expected a baked squad and ready grid.");
                        return;
                    }
                    using var list = q.ToEntityArray(Allocator.Temp);
                    _units = list.ToArray().OrderBy(e => em.GetComponentData<UnitId>(e).Value).ToArray();
                    Time.timeScale = 1;
                    _index = 0;
                    Setup(em, world);
                    return;
                }
                float seconds = Time.time - _begin;
                if (seconds < _next) return;
                _next = seconds + .25f;
                int arrived = 0;
                _waiting = _rejected = 0;
                string name = Cases[_index];
                using var log = new StreamWriter(Path.Combine(Folder, name + ".txt"), true);
                for (int i = 0; i < _count; i++)
                {
                    Entity e = _units[i];
                    var n = em.GetComponentData<UnitNavigationState>(e);
                    var p = em.GetComponentData<UnitMovementProgress>(e);
                    var t = em.GetComponentData<LocalTransform>(e).Position;
                    var a = em.GetComponentData<UnitArrivalState>(e);
                    if (_command == 0) _command = n.Command;
                    bool rejected = _index == 5 && (n.Status == NavigationMoveStatus.InvalidEndpoint ||
                        (n.Status == NavigationMoveStatus.Unreachable && n.Assignment == DestinationKind.NoSpace));
                    if (rejected) _rejected++;
                    if (n.Command == 0 || n.Command != _command || n.Owner != e || (n.Failed && !rejected) ||
                        (n.Count > 0 && !nav.OwnsRoute(n)) ||
                        (n.CanMove && n.Count == 0) || !em.IsComponentEnabled<UnitSelected>(e))
                        _badRoutes++;
                    if (n.Status == NavigationMoveStatus.Arrived &&
                        math.distance(t.xz, n.Destination) < .01f && !em.IsComponentEnabled<UnitMoveTarget>(e)) arrived++;
                    if (n.Recovery.Holding && p.State == UnitMovementState.Waiting) _waiting++;
                    if (_building.Contains(new Vector3(t.x, _building.center.y, t.z))) _inside++;
                    for (int j = _count; j < _units.Length; j++)
                        _minimumGap = math.min(_minimumGap, math.distance(t.xz, em.GetComponentData<LocalTransform>(_units[j]).Position.xz));
                    log.WriteLine($"{seconds:F2} #{em.GetComponentData<UnitId>(e).Value} {t.x:F2},{t.z:F2} goal={n.Destination.x:F2},{n.Destination.y:F2} {n.Status} {p.State}/{p.Reason} probes={p.ProbeCount} {n.Recovery.Phase}/{n.Recovery.Outcome} cmd={n.Command} req={n.RequestId} route={n.Cursor}/{n.Count} owned={nav.OwnsRoute(n)} arrival={a.Status}");
                }
                log.WriteLine($"total={arrived}/{_count} submitted={nav.Submitted-_submitted} searches={recovery.SearchesStarted-_started} found={recovery.SearchesFound-_found} retries={recovery.RetryCount-_retries} wall={nav.WallSearches-_wall} routes={nav.WallRoutes-_routes}");
                if (seconds > (_index == 1 ? 6 : 4) && !File.Exists(Path.Combine(Folder, name + ".png")))
                    ScreenCapture.CaptureScreenshot(Path.Combine(Folder, name + ".png"));
                if (seconds < (_index == 5 ? 2 : _index == 1 ? 25 : 19) && arrived != _count) return;
                bool result = _badRoutes == 0 && _inside == 0 && _minimumGap >= .919f &&
                    nav.Submitted - _submitted + _rejected == _count && nav.WallSearches - _wall <= _count &&
                    (_index == 5 ? _rejected == _count && arrived == 0 :
                     _index == 2 ? arrived == 0 && _waiting == _count && nav.WallRoutes == _routes :
                        arrived == _count && (_index != 1 || nav.WallRoutes > _routes));
                string summary = $"{name} {(result ? "PASS" : "FAIL")} t={seconds:F2} arrived={arrived}/{_count} waiting={_waiting} rejected={_rejected} invalid={_badRoutes} inside={_inside} minGap={_minimumGap:F3} submitted={nav.Submitted-_submitted} searches={recovery.SearchesStarted-_started} retries={recovery.RetryCount-_retries} wall={nav.WallSearches-_wall} routes={nav.WallRoutes-_routes}";
                File.AppendAllText(Path.Combine(Folder, "results.txt"), summary + Environment.NewLine);
                if (!result) Debug.LogError(summary);
                if (++_index < Cases.Length) Setup(em, world);
                else Finish();
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(Folder, "error.txt"), error.ToString());
                Finish();
            }
        }

        [MenuItem("PROJECTLEGION/Frontier Outpost/Report selected navigation")]
        private static void Report()
        {
            if (!Application.isPlaying) return;
            var em = World.DefaultGameObjectInjectionWorld.EntityManager;
            using var query = em.CreateEntityQuery(typeof(UnitSelected), typeof(UnitNavigationState), typeof(UnitId), typeof(UnitMovementProgress));
            using var selected = query.ToEntityArray(Allocator.Temp);
            foreach (var entity in selected)
            {
                var n = em.GetComponentData<UnitNavigationState>(entity);
                var p = em.GetComponentData<UnitMovementProgress>(entity);
                Debug.Log($"Drone {em.GetComponentData<UnitId>(entity).Value} command {n.Command} goal {n.Destination} " +
                    $"{n.Assignment} {n.Status} {p.State}/{p.Reason} recovery {n.Recovery.Phase}/{n.Recovery.Outcome} wall search {n.WallSearchAttempted}");
            }
        }

        private static void Finish()
        {
            Debug.Log("Frontier navigation traces saved in " + Folder);
            SessionState.EraseString(Key);
            EditorApplication.ExitPlaymode();
        }
    }
}