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
    internal static class BasinChecks
    {
        private const string Key = "Frontier.BasinChecks";
        private static string Folder => SessionState.GetString(Key, "");
        private static readonly Vector3[] Goals = { new(3,6,38), new(2,0,-3), new(-15,6,33), new(3,3,28) };
        private static Entity[] _units;
        private static int _leg, _frame, _errors;
        private static float _start, _finish, _maxError;
        private static bool _shot;
        private static float _orderAt;
        private static bool _markerShot;
        private static RtsCameraController _rig;

        // Drive the regular controller, including its distance and map clamps.
        private static void Frame(Vector3 lookAt, float distance, float yaw)
        {
            var delta = _rig.transform.InverseTransformDirection(lookAt - _rig.transform.position);
            float zoom = -Camera.main.transform.localPosition.z - distance;
            float turn = Mathf.DeltaAngle(_rig.transform.eulerAngles.y, yaw);
            float dt = Mathf.Min(.05f, Time.deltaTime);
            _rig.Step(new Vector2(delta.x, delta.z) * .16f, Mathf.Clamp(turn * .035f,-1,1),
                zoom * dt, false, dt);
        }
        private static readonly bool[] Crossed = new bool[12];

        static BasinChecks()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredEditMode) SessionState.EraseString(Key);
            };
        }

        [MenuItem("PROJECTLEGION/Frontier Outpost/Run basin checks")]
        public static void Run()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode ||
                SceneManager.GetActiveScene().name != "FrontierOutpost" || SceneManager.GetActiveScene().isDirty)
                throw new InvalidOperationException("Open saved FrontierOutpost first.");
            string path = Path.GetFullPath("../.utmp/V02/" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(path);
            SessionState.SetString(Key, path);
            _units = null;
            _leg = _errors = 0;
            _finish = _maxError = 0;
            EditorApplication.EnterPlaymode();
        }

        private static void Log(string line) => File.AppendAllText(Path.Combine(Folder,"results.txt"), line+"\n");
        private static void Shot(string name) => ScreenCapture.CaptureScreenshot(Path.Combine(Folder,name+".png"));

        private static void CheckInput(World world, EntityManager em)
        {
            var camera = Camera.main;
            var selection = world.GetOrCreateSystemManaged<UnitSelectionSystem>();
            int Count() => _units.Count(e => em.IsComponentEnabled<UnitSelected>(e));
            for (int i = 0; i < 2; i++)
            {
                Vector3 p = em.GetComponentData<LocalTransform>(_units[i]).Position;
                selection.SelectSingle(camera.ScreenPointToRay(camera.WorldToScreenPoint(p + Vector3.up*.4f)), 500, i == 1);
                Log($"T6 single/additive {Count()} expected {i+1}");
                if (Count() != i+1) _errors++;
            }
            selection.SelectBox(camera, camera.pixelRect, false);
            Log($"T6 box {Count()}");
            if (Count() != 12) throw new Exception("Box selection failed");
            var ground = BasinSurface.Active.GetComponent<MeshFilter>();
            foreach (var p in new[]{Goals[1],new Vector3(3,3,28),Goals[0],new Vector3(-14,3,24)})
            {
                var ray = camera.ScreenPointToRay(camera.WorldToScreenPoint(p));
                bool ok = RtsMoveCommandInput.TryGetGroundPoint(ground,ray,500,out var hit);
                Log($"T4 target {p} resolved {ok} {hit}");
                if (p.x == -14 ? ok : !ok || Vector3.Distance(hit,p) > .01f) _errors++;
            }
        }

        private static void Order(World world)
        {
            Array.Clear(Crossed,0,12);
            _start = Time.time;
            _shot = _markerShot = false;
            var ground = BasinSurface.Active.GetComponent<MeshFilter>();
            var screen = Camera.main.WorldToScreenPoint(Goals[_leg]);
            if (!Camera.main.pixelRect.Contains(screen)) throw new Exception("Offscreen click");
            var ray = Camera.main.ScreenPointToRay(screen);
            if (!RtsMoveCommandInput.TryGetGroundPoint(ground,ray,500,out var hit) ||
                Vector3.Distance(hit, Goals[_leg]) > .01f) throw new Exception("Missed goal");
            UnityEngine.Object.FindFirstObjectByType<RtsMoveCommandInput>()
                .Submit(world.GetExistingSystemManaged<UnitMoveCommandSystem>(), hit);
            var marker = GameObject.Find("Move Target");
            Log($"marker {marker?.transform.position}");
            if (!marker || Vector3.Distance(marker.transform.position,hit) > .06f) _errors++;
        }

        private static void Tick()
        {
            if (!EditorApplication.isPlaying || Time.time < 4f || Folder.Length == 0 || _frame == Time.frameCount) return;
            _frame = Time.frameCount;
            try
            {
                if (_finish > 0)
                {
                    if (Time.time > _finish) Stop();
                    return;
                }
                var world = World.DefaultGameObjectInjectionWorld;
                var em = world.EntityManager;
                var nav = world.GetExistingSystemManaged<UnitNavigationSystem>();
                if (_units == null)
                {
                    using var query = em.CreateEntityQuery(typeof(UnitTag));
                    if (query.CalculateEntityCount()!=12 || !nav.GridReady)
                    {
                        if (Time.time > 15) throw new Exception("Missing grid or squad");
                        return;
                    }
                    using var list = query.ToEntityArray(Allocator.Temp);
                    _units = list.ToArray().OrderBy(e=>em.GetComponentData<UnitId>(e).Value).ToArray();
                    CheckInput(world,em);
                    _rig = UnityEngine.Object.FindFirstObjectByType<RtsCameraController>();
                    Shot("basin");
                    _orderAt = Time.time + 2;
                    return;
                }
                if (_orderAt > 0)
                {
                    Frame(Goals[_leg], 39f, 16);
                    if (Time.time < _orderAt) return;
                    _orderAt = 0;
                    Order(world);
                    return;
                }
                float elapsed = Time.time - _start;
                if (elapsed < .08f) return;
                if (!_markerShot)
                {
                    Shot("marker" + (_leg + 1));
                    _markerShot = true;
                }
                var rig = _rig;
                Vector3 center = Vector3.zero;
                foreach (var unit in _units)
                    center += (Vector3)em.GetComponentData<LocalTransform>(unit).Position / 12;
                Frame(center, _leg == 2 ? 38 : 29, _leg == 1 ? -25 : 28);
                if (Camera.main.transform.position.y <= 6f) _errors++;
                int arrived = 0, onRamp = 0;
                for (int i = 0; i < 12; i++)
                {
                    var e = _units[i];
                    var n = em.GetComponentData<UnitNavigationState>(e);
                    Vector3 p = em.GetComponentData<LocalTransform>(e).Position;
                    if (n.Owner != e || n.Command == 0 || math.distance(n.CommandClick,(float3)Goals[_leg])>.01f ||
                        (n.Count>0 && !nav.OwnsRoute(n))) _errors++;
                    if (!BasinSurface.Active.Ground.Raycast(new Ray(p+Vector3.up*10, Vector3.down),out var hit,20)
                        || hit.normal.y < .865f) _errors++;
                    _maxError = Mathf.Max(_maxError, Mathf.Abs(p.y-hit.point.y));
                    if (p.y > .25f && p.y < 5.75f)
                    {
                        if (p.x < -3 || p.x > 9) _errors++;
                        else { onRamp++; Crossed[i] = true; }
                    }
                    if (n.Status == NavigationMoveStatus.Arrived && math.distance(n.Destination,new float2(p.x,p.z))<.01f &&
                        !em.IsComponentEnabled<UnitMoveTarget>(e) && (_leg == 3 || Mathf.Abs(p.y-Goals[_leg].y)<.01f)) arrived++;
                }
                if (!_shot && (_leg == 2 ? Crossed.All(v=>v) && center.x < -4 : onRamp >= 10 && Mathf.Abs(center.z-28) < 1.5f))
                {
                    Shot("ramp"+(_leg+1));
                    _shot = true;
                }
                if (elapsed < 45 && arrived < 12) return;
                int crossed = Crossed.Count(v=>v);
                Log($"rig {rig.transform.position} yaw {rig.transform.eulerAngles.y} zoom {Camera.main.transform.localPosition.z}");
                Log($"T{_leg+1} arrived={arrived} ramp={crossed} seconds={elapsed:F2} maxYError={_maxError:F5} cumulativeErrors={_errors}");
                foreach (var e in _units)
                {
                    var n = em.GetComponentData<UnitNavigationState>(e);
                    Log($"{em.GetComponentData<UnitId>(e).Value} {n.Status} {n.Destination} {em.GetComponentData<LocalTransform>(e).Position}");
                }
                Shot(new[]{"plateau","return","cliff","incline"}[_leg]);
                if (arrived != 12 || crossed != 12 || _maxError > .01f) _errors++;
                if (++_leg == Goals.Length || arrived != 12)
                {
                    Log($"Final errors={_errors}");
                    _finish = Time.time+.6f;
                }
                else _orderAt = Time.time + 3;
            }
            catch (Exception ex) { Log(ex.ToString()); Stop(); }
        }

        private static void Stop()
        {
            SessionState.EraseString(Key);
            EditorApplication.ExitPlaymode();
        }
    }
}
