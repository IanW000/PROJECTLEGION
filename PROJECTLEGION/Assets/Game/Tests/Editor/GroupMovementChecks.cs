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
using Object = UnityEngine.Object;

namespace ProjectLegion.Frontier.Tests
{
    [InitializeOnLoad]
    internal static class GroupMovementChecks
    {
        private const string Key = "Frontier.GroupChecks";
        private static readonly int[] Cases = { 1, 2, 3, 4, 5, 6, -1, -2, -3 };
        private static string Folder => SessionState.GetString(Key, "");
        private static Entity[] _units;
        private static int _case, _count, _requests, _local, _retry, _wall, _routes;
        private static float _start, _next;
        private static bool _gate, _first;
        private static int _geometry;
        private static Vector3 _origin;
        private static float2 _click;
        private static readonly float2[] Starts = new float2[12], Slots = new float2[12];
        private static readonly bool[] Moved = new bool[12], Passed = new bool[12];
        private static readonly GameObject[] Rails = new GameObject[2];
        private static int _errors, _inside;
        private static float _minGap;
        private static ulong _command;
        private static readonly float2[,] Assigned = new float2[4,12], Final = new float2[4,12];
        private static readonly NavigationMoveStatus[,] Status = new NavigationMoveStatus[4,12];
        private static readonly float2[] Initial = new float2[12];
        private static string Name => "G" + math.abs(Cases[_case]) + (Cases[_case] < 0 ? "-reverse" : "");

        static GroupMovementChecks()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredEditMode) SessionState.EraseString(Key);
            };
        }

        [MenuItem("PROJECTLEGION/Frontier Outpost/Run adaptive movement checks")]
        private static void Run()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.isDirty || scene.path != "Assets/Game/Scenes/FrontierOutpost.unity" ||
                EditorApplication.isPlayingOrWillChangePlaymode) return;
            var path = Path.GetFullPath("../.utmp/V011/" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(path);
            SessionState.SetString(Key, path);
            _units = null;
            EditorApplication.EnterPlaymode();
        }

        // A 2.1 m opening leaves exactly one column after whole-cell footprint clearance.
        private static void Gate(int kind, UnitNavigationSystem nav)
        {
            int geometry = kind == 2 || kind == 3 ? kind : 0;
            if (_geometry == geometry) return;
            _geometry = geometry;
            bool enabled = geometry != 0;
            _gate = enabled;
            for (int i = 0; i < 2; i++)
            {
                if (!Rails[i])
                {
                    var rail = Rails[i] = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    rail.name = "Play Mode passage fixture";
                    rail.layer = 2;
                    rail.transform.position = new Vector3(2.5f + (i == 0 ? -3.05f : 3.05f), .45f, 7);
                    rail.transform.localScale = new Vector3(4, .9f, 11);
                    rail.GetComponent<Renderer>().sharedMaterial =
                        AssetDatabase.LoadAssetAtPath<Material>("Assets/Game/Art/Materials/Ceramic.mat");
                }
                Rails[i].SetActive(enabled);
                float offset = geometry == 3 ? 2.84f : 3.05f;
                Rails[i].transform.position = new Vector3(2.5f + (i == 0 ? -offset : offset), .45f, 7);
            }
            var authoring = Object.FindFirstObjectByType<NavigationGridAuthoring>();
            // Only the physical single-file test uses a finer lattice. Keep the scene's
            // radius, whole-cell clearance and collision settings for every fixture.
            var so = new SerializedObject(authoring);
            so.FindProperty("_settings.CellSize").floatValue = geometry == 3 ? .5f : 1;
            so.FindProperty("_settings.Size").vector2IntValue = geometry == 3 ? new Vector2Int(104, 96) : new Vector2Int(116, 88);
            so.ApplyModifiedPropertiesWithoutUndo();
            authoring.transform.position = geometry == 3 ? new Vector3(-23.75f, 0, -20) : _origin;
            authoring.Build();
            nav.Configure(true, authoring.Grid);
        }

        private static void Setup(World world, UnitNavigationSystem nav, UnitNavigationRecoverySystem recovery)
        {
            var em = world.EntityManager;
            int kind = math.abs(Cases[_case]);
            Gate(kind, nav);
            _count = kind == 5 ? 4 : 12;
            _click = kind switch
            {
                1 => new float2(3, 9), 2 => new float2(2.5f, 7), 3 => new float2(2.5f, 17),
                4 => new float2(13, 8), 5 => new float2(2, 10), _ => new float2(-9, 5)
            };
            if (Cases[_case] < 0 && Cases[_case - 1] > 0)
            {
                // Instantiate the full linked graphics groups in reverse stable ID order.
                var previous = _units;
                _units = new Entity[12];
                for (int i = 11; i >= 0; i--) _units[i] = em.Instantiate(previous[i]);
                foreach (var old in previous) em.DestroyEntity(old);
            }
            using var buffer = new NativeArray<FormationSlotAssignment.Unit>(_count, Allocator.Temp);
            var sample = buffer;
            for (int i = 0; i < 12; i++)
            {
                var e = _units[i];
                float2 p = new float2(2 + (i % 4 - 1.5f) * 1.65f, -3 + (i / 4 - 1) * 1.65f);
                if (kind == 5)
                    p = i < 4 ? new float2(2 + (i % 2 - .5f) * 1.65f, -3 + i / 2 * 1.65f)
                        : new float2(2 + (i - 7.5f) * .98f, 2);
                Starts[i] = p;
                Passed[i] = Moved[i] = false;
                var t = em.GetComponentData<LocalTransform>(e);
                t.Position = new float3(p.x, 0, p.y);
                em.SetComponentData(e, t);
                em.SetComponentEnabled<UnitSelected>(e, i < _count);
                em.SetComponentEnabled<UnitMoveTarget>(e, false);
                em.SetComponentData(e, default(UnitNavigationState));
                em.SetComponentData(e, default(UnitMovementProgress));
                em.SetComponentData(e, default(UnitArrivalState));
                if (i < _count) sample[i] = new FormationSlotAssignment.Unit
                    { Entity = e, Id = em.GetComponentData<UnitId>(e).Value, Position = p };
            }
            var f = FormationSlotAssignment.Sort(sample, _click, 1.65f);
            for (int i = 0; i < _count; i++) Slots[Array.IndexOf(_units, sample[i].Entity)] = f.GetSlot(i);
            _requests = nav.Submitted;
            _local = recovery.SearchesStarted;
            _retry = recovery.RetryCount;
            _wall = nav.WallSearches;
            _routes = nav.WallRoutes;
            _command = 0;
            _errors = _inside = 0;
            _minGap = float.MaxValue;
            _first = true;
            _start = Time.time;
            _next = .15f;
            world.GetExistingSystemManaged<UnitMoveCommandSystem>().IssueMove(new float3(_click.x, 0, _click.y), 1.65f);
        }

        private static void Tick()
        {
            if (!EditorApplication.isPlaying || Time.time < 1.5f || Folder.Length == 0) return;
            try
            {
                var world = World.DefaultGameObjectInjectionWorld;
                var em = world.EntityManager;
                var nav = world.GetExistingSystemManaged<UnitNavigationSystem>();
                var recovery = world.GetExistingSystemManaged<UnitNavigationRecoverySystem>();
                if (_units == null)
                {
                    using var q = em.CreateEntityQuery(typeof(UnitTag));
                    if (q.CalculateEntityCount() != 12 || !nav.GridReady)
                    {
                        if (Time.time > 12) throw new Exception("Missing squad or grid.");
                        return;
                    }
                    using var list = q.ToEntityArray(Allocator.Temp);
                    _units = list.ToArray().OrderBy(e => em.GetComponentData<UnitId>(e).Value).ToArray();
                    _case = 0;
                    _origin = Object.FindFirstObjectByType<NavigationGridAuthoring>().transform.position;
                    _geometry = 0;
                    _gate = false;
                    Setup(world, nav, recovery);
                    return;
                }
                float dt = Time.time - _start;
                if (dt < _next) return;
                _next = dt + .2f;
                int arrived = 0, rejected = 0, waiting = 0, assigned = 0, preferred = 0, loose = 0;
                using var log = new StreamWriter(Path.Combine(Folder, Name + ".txt"), true);
                using var finder = _first ? new NavigationPathfinder(nav.RecoveryGrid.Size.x * nav.RecoveryGrid.Size.y) : null;
                for (int i = 0; i < _count; i++)
                {
                    var e = _units[i];
                    var n = em.GetComponentData<UnitNavigationState>(e);
                    var p = em.GetComponentData<UnitMovementProgress>(e);
                    float2 x = em.GetComponentData<LocalTransform>(e).Position.xz;
                    bool walk = nav.TryFormationCells(Starts[i], Slots[i], out var from, out var to);
                    if (walk) preferred++;
                    if (_first)
                    {
                        string path = walk ? finder.Search(nav.RecoveryGrid, from, to).Status.ToString() : "InvalidEndpoint";
                        log.WriteLine($"id={i+1} entity={e.Index} click={n.CommandClick.xz} slot={Slots[i]} walk={walk} static={path} initial={n.Status}/{p.State}");
                    }
                    if (_command == 0) _command = n.Command;
                    if (n.Command != _command || n.Command == 0 || !n.CommandClick.xz.Equals(_click) ||
                        n.Owner != e || (n.Count > 0 && !nav.OwnsRoute(n)) || !em.IsComponentEnabled<UnitSelected>(e)) _errors++;
                    if (n.Failed) rejected++;
                    else assigned++;
                    if (_first) Initial[i] = n.Destination;
                    if (_first) log.WriteLine($"assignment #{i+1} {n.Assignment} point={n.Destination.x:R},{n.Destination.y:R}");
                    if (n.Assignment == DestinationKind.Loose) loose++;
                    if (n.Status == NavigationMoveStatus.Arrived && math.distance(x, n.Destination) < .01f &&
                        !em.IsComponentEnabled<UnitMoveTarget>(e)) arrived++;
                    if (p.State == UnitMovementState.Waiting) waiting++;
                    if (math.distance(x, Starts[i]) > .2f) Moved[i] = true;
                    if (_gate && x.y > 6 && x.y < 8 && math.abs(x.x - 2.5f) < .65f) Passed[i] = true;
                    if (_gate && Rails.Any(r => r.GetComponent<Collider>().bounds.SqrDistance(new Vector3(x.x,.4f,x.y)) < .459f * .459f)) _inside++;
                    for (int j = i + 1; j < 12; j++)
                        _minGap = math.min(_minGap, math.distance(x, em.GetComponentData<LocalTransform>(_units[j]).Position.xz));
                    log.WriteLine($"{dt:F2} #{i+1} pos={x.x:F3},{x.y:F3} target={n.Destination.x:F3},{n.Destination.y:F3} {n.Assignment} {n.Status} {p.State}/{p.Reason} {n.Recovery.Phase}/{n.Recovery.Outcome} cmd={n.Command} owner={n.Owner.Index} route={n.Cursor}/{n.Count} owned={nav.OwnsRoute(n)} moved={Moved[i]}");
                }
                _first = false;
                if (dt > 3 && !File.Exists(Path.Combine(Folder, Name + ".png")))
                    ScreenCapture.CaptureScreenshot(Path.Combine(Folder, Name + ".png"));
                if (dt > 7 && _gate && !File.Exists(Path.Combine(Folder, Name + "-late.png")))
                    ScreenCapture.CaptureScreenshot(Path.Combine(Folder, Name + "-late.png"));
                if (dt < 20 && (arrived + rejected < _count || dt < .5f)) return;
                int kind = math.abs(Cases[_case]);
                int changed = 0, differentStatus = 0;
                float drift = 0;
                for (int i = 0; i < _count; i++)
                {
                    var e = _units[i];
                    var n = em.GetComponentData<UnitNavigationState>(e);
                    var pos = em.GetComponentData<LocalTransform>(e).Position.xz;
                    if (n.Failed) continue;
                    if (!nav.TryFormationCells(Starts[i], Initial[i], out _, out _)) _errors++;
                    for (int j = 0; j < i; j++)
                    {
                        var previous = em.GetComponentData<UnitNavigationState>(_units[j]);
                        if (!previous.Failed && math.distance(Initial[i], Initial[j]) < .919f) _errors++;
                    }
                    if (kind > 3) continue;
                    if (Cases[_case] > 0)
                    {
                        Assigned[kind,i] = Initial[i];
                        Final[kind,i] = pos;
                        Status[kind,i] = n.Status;
                    }
                    else
                    {
                        if (!Assigned[kind,i].Equals(Initial[i])) changed++;
                        if (Status[kind,i] != n.Status) differentStatus++;
                        drift = math.max(drift, math.distance(Final[kind,i], pos));
                    }
                }
                bool ok = _errors == 0 && _inside == 0 && _minGap >= .919f && changed == 0 &&
                    (kind switch
                    {
                        1 => arrived == 12 && preferred == 12 && loose == 0,
                        2 => preferred < 12 && loose > 1 && Moved.Count(v => v) >= assigned,
                        3 => assigned == 12 && Passed.Count(v => v) >= 2,
                        4 => arrived == 12,
                        5 => arrived == 4 && nav.WallRoutes > _routes,
                        _ => rejected == 12 && arrived == 0 && nav.Submitted == _requests
                    });
                string summary = $"{Name} t={dt:F2} units={_count} preferred={preferred} assigned={assigned} loose={loose} rejected={rejected} moved={Moved.Count(v=>v)} arrived={arrived} waiting={waiting} through={Passed.Count(v=>v)} errors={_errors} inside={_inside} gap={_minGap:F3} submissions={nav.Submitted-_requests} local={recovery.SearchesStarted-_local} retries={recovery.RetryCount-_retry} wall={nav.WallSearches-_wall}/{nav.WallRoutes-_routes} changed={changed} statusDifferences={differentStatus} drift={drift:F4} ok={ok}";
                if (!ok) Debug.LogError(summary);
                File.AppendAllText(Path.Combine(Folder, "results.txt"), summary + Environment.NewLine);
                if (++_case < Cases.Length) Setup(world, nav, recovery);
                else Finish();
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(Folder, "error.txt"), ex.ToString());
                Finish();
            }
        }

        private static void Finish()
        {
            Debug.Log("Group movement evidence " + Folder);
            SessionState.EraseString(Key);
            EditorApplication.ExitPlaymode();
        }
    }
}