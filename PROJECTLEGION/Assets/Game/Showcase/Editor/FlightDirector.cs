using System;
using System.IO;
using System.Linq;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEditor.Media;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace ProjectLegion.Showcase.Editor
{
    [InitializeOnLoad]
    public static class FlightDirector
    {
        private const string Key = "Kestrel.Take";
        private const string Scene = "Assets/Game/Scenes/FrontierOutpost_Showcase.unity";
        private const string Menu = "PROJECTLEGION/Showcase/";
        private static readonly FlightPlan[] Plans = FlightPlan.Reel;
        private static string Folder => SessionState.GetString(Key,"");
        private static ShowcaseStage _stage;
        private static Entity[] Units => _stage.Roster;
        private static Camera _camera;
        private static RenderTexture _target;
        private static Texture2D _image;
        private static MediaEncoder _movie, _clip;
        private static World _world;
        private static EntityManager Em => _world.EntityManager;
        private static UnitNavigationSystem _nav;
        private static UnitNavigationRecoverySystem _recovery;
        private static int _shot, _last, _frame, _seen, _first, _wall, _search, _retry, _replans;
        private static int _entry, _blockedAt, _movingPairs;
        private static int _arrived, _errors, _waiting, _finishedAt, _firstWall, _exit;
        private static float _minimum, _maxHeightError, _minMeeting;
        private static readonly bool[] Entered = new bool[12], Passed = new bool[12];
        private static readonly float3[] Previous = new float3[24];
        private static bool _record;
        private static FlightPlan Plan => Plans[_shot];

        static FlightDirector()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode && Folder.Length != 0) Close();
                if (state == PlayModeStateChange.EnteredEditMode && SessionState.GetBool(Key+"Quit",false))
                {
                    SessionState.EraseBool(Key+"Quit");
                    EditorApplication.Exit(SessionState.GetInt(Key+"Result",0));
                }
            };
        }

        [MenuItem(Menu+"Record all demo shots")]
        public static void Record() => Start(0,5,true);
        [MenuItem(Menu+"Check all shots")]
        public static void Check() => Start(0,5,false);
        [MenuItem(Menu+"Record/01 Plaza")] public static void Plaza() => Start(0,0,true);
        [MenuItem(Menu+"Record/02 Transfer")] public static void Transfer() => Start(1,1,true);
        [MenuItem(Menu+"Record/03 Crossing")] public static void Crossing() => Start(2,2,true);
        [MenuItem(Menu+"Record/04 Recovery")] public static void Recovery() => Start(3,3,true);
        [MenuItem(Menu+"Record/05 Ascent")] public static void Ascent() => Start(4,4,true);
        [MenuItem(Menu+"Record/06 Basin")] public static void Basin() => Start(5,5,true);

        private static void Start(int first, int last, bool record)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || PrefabStageUtility.GetCurrentPrefabStage()!=null)
                throw new InvalidOperationException("Return to Edit Mode first.");
            for(int i=0;i<SceneManager.sceneCount;i++)
                if(SceneManager.GetSceneAt(i).isDirty) throw new InvalidOperationException("Save changes before recording.");
            EditorSceneManager.OpenScene(Scene);
            string path = Path.GetFullPath("../.utmp/Showcase/V03/"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            Directory.CreateDirectory(path);
            SessionState.SetString(Key,path);
            SessionState.SetInt(Key+"First",first);
            SessionState.SetInt(Key+"Last",last);
            SessionState.SetBool(Key+"Record",record);
            SessionState.SetBool(Key+"Quit",Application.isBatchMode);
            SessionState.SetInt(Key+"Result",0);
            _stage = null;
            _seen = -1;
            Debug.Log("Showcase: "+path);
            EditorApplication.EnterPlaymode();
        }

        private static void Log(string line) => File.AppendAllText(Path.Combine(Folder,"takes.txt"),line+"\n");

        private static MediaEncoder Encoder(string name) => new(Path.Combine(Folder,name+".mp4"),
            new VideoTrackAttributes { width=1920, height=1080, frameRate=new MediaRational(30),
                includeAlpha=false, bitRateMode=VideoBitrateMode.High });

        private static void Tick()
        {
            if (!EditorApplication.isPlaying || Folder.Length==0 || Time.frameCount==_seen) return;
            try
            {
                if (!_stage)
                {
                    if (Time.time > 30) throw new Exception("Roster or navigation did not initialize");
                    if (Time.time < 2) return;
                    var stage = Object.FindFirstObjectByType<ShowcaseStage>();
                    if (!stage || stage.Roster == null) return;
                    _world = World.DefaultGameObjectInjectionWorld;
                    _nav = _world.GetExistingSystemManaged<UnitNavigationSystem>();
                    if (!_nav.GridReady) return;
                    _stage = stage;
                    _recovery = _world.GetExistingSystemManaged<UnitNavigationRecoverySystem>();
                    _camera = Camera.main;
                    Object.FindFirstObjectByType<RtsCameraController>().enabled=false;
                    Object.FindFirstObjectByType<RtsCameraInput>().enabled=false;
                    Object.FindFirstObjectByType<RtsSelectionController>().enabled=false;
                    _record = SessionState.GetBool(Key+"Record",false);
                    _shot = _first = SessionState.GetInt(Key+"First",0);
                    _last = SessionState.GetInt(Key+"Last",5);
                    _target = new RenderTexture(1920,1080,24,RenderTextureFormat.ARGB32);
                    _image = new Texture2D(1920,1080,TextureFormat.RGBA32,false);
                    Time.captureFramerate=30;
                    if (_record && _first!=_last) _movie=Encoder("PROJECTLEGION_V0.3_Showcase_1080p");
                    Log($"path={Folder} fps=30 recording={_record} first={_first+1} last={_last+1}");
                    Log($"roster={Units.Length} mesh={stage.drone.name} slots={stage.drone.subMeshCount} shader={stage.visibility.shader.isSupported}");
                    ResetTake();
                }
                if (_seen>=0 && _frame>=0 && Time.frameCount!=_seen+1)
                    throw new Exception($"Frame discontinuity {_seen} -> {Time.frameCount}");
                _seen=Time.frameCount;
                Plan.Pose(_camera,Mathf.Clamp01((float)_frame/(Plan.Frames-1)));
                if (_frame<0)
                {
                    if (_frame==-2) Render(false,null);
                    _frame++;
                    return;
                }
                if (_frame==0)
                {
                    if (_record) _clip=Encoder(Plan.Name);
                    if (_shot!=5) Move(0,12,Plan.Goal);
                }
                if (_shot==2 && _frame==2) Move(20,4,new Vector3(3.1f,0,-12));
                if (_shot==2 && _frame==4) Select(0,12);
                if (!_record && _shot==4 && _frame==65)
                {
                    Select(0,0);
                    Render(false,"occluded_unselected");
                    Select(0,12);
                    Render(false,"occluded_selected");
                }
                Measure();
                bool evidence = _frame==0 || _frame==Plan.Frames-1 || _frame%45==22 ||
                    (_shot==4 && _frame%10==0);
                if (_record || evidence) Render(_record, evidence ? $"{Plan.Name}_{_frame:D3}" : null);
                if (++_frame<Plan.Frames) return;
                _clip?.Dispose();
                _clip=null;
                Summary();
                if (_shot==_last) Finish();
                else { _shot++; ResetTake(); }
            }
            catch(Exception e)
            {
                Log(e.ToString());
                Debug.LogException(e);
                SessionState.SetInt(Key+"Result",1);
                Finish();
            }
        }

        private static void Select(int start,int count)
        {
            var em=Em;
            for(int i=0;i<Units.Length;i++)
                em.SetComponentEnabled<UnitSelected>(Units[i], i>=start && i<start+count);
        }

        private static void Move(int start,int count,Vector3 destination)
        {
            Select(start,count);
            // Allow late arrivals between settled ranks after passing either end of the wall.
            if (_shot == 3)
            {
                _world.GetExistingSystemManaged<UnitMoveCommandSystem>().IssueMove((float3)destination, 2.1f);
                return;
            }
            Object.FindFirstObjectByType<RtsMoveCommandInput>().Submit(
                _world.GetExistingSystemManaged<UnitMoveCommandSystem>(),destination);
        }

        private static void ResetTake()
        {
            var em=Em;
            _frame=-18;
            _wall=_nav.WallRoutes;
            _search=_nav.WallSearches;
            _retry=_recovery.RetryCount;
            _replans=_recovery.SearchesStarted;
            _minimum=_minMeeting=100;
            _maxHeightError=0;
            _arrived=_errors=_waiting=0;
            _entry=_blockedAt=_finishedAt=_firstWall=_exit=-1;
            _movingPairs=0;
            Array.Clear(Entered,0,12);
            Array.Clear(Passed,0,12);
            bool gate=_shot==1;
            _stage.corridor.SetActive(gate);
            var grid=Object.FindFirstObjectByType<NavigationGridAuthoring>();
            var so=new SerializedObject(grid);
            so.FindProperty("_settings.CellSize").floatValue=gate ? .5f : 1;
            so.FindProperty("_settings.Size").vector2IntValue=gate?new Vector2Int(104,96):new Vector2Int(116,88);
            so.ApplyModifiedPropertiesWithoutUndo();
            grid.transform.position=gate?new Vector3(-23.75f,0,-20):new Vector3(-58,0,-44);
            Physics.SyncTransforms();
            grid.Build();
            _nav.Configure(true,grid.Grid);
            for(int i=0;i<Units.Length;i++)
            {
                var e=Units[i];
                Vector3 p=Plan.Start+new Vector3(i%4-1.5f,0,i/4-1)*1.65f;
                if(i>=12) p=new Vector3(-12+(i-12)%4*1.65f,0,-17+(i-12)/4*1.65f);
                if(_shot==3 && i>=12 && i<20) p=new Vector3(2+(i-15.5f)*.98f,0,-10);
                if(_shot==2 && i>=20) p=new Vector3(3.1f+(i%2-.5f)*1.65f,0,10+(i-20)/2*1.65f);
                var t=em.GetComponentData<LocalTransform>(e);
                t.Position=Previous[i]=p;
                t.Rotation=quaternion.identity;
                em.SetComponentData(e,t);
                em.SetComponentEnabled<UnitMoveTarget>(e,false);
                em.SetComponentData(e,default(UnitNavigationState));
                em.SetComponentData(e,default(UnitMovementProgress));
                em.SetComponentData(e,default(UnitArrivalState));
                em.SetComponentData(e,default(UnitAvoidanceVelocity));
                em.SetComponentData(e,default(UnitOverlapCorrection));
            }
            Select(0,12);
        }

        private static void Measure()
        {
            var em=Em;
            _arrived=0;
            int waiting=0;
            for(int i=0;i<Units.Length;i++)
            {
                var e=Units[i];
                float3 p=em.GetComponentData<LocalTransform>(e).Position;
                if (_shot==3 && i>=12 && i<20 && math.distance(p,new float3(2+(i-15.5f)*.98f,0,-10))>.01f) _errors++;
                if(math.distance(p,Previous[i])>.5f) _errors++;
                Previous[i]=p;
                for(int j=0;j<i;j++)
                {
                    float d=math.distance(p.xz,Previous[j].xz);
                    _minimum=math.min(_minimum,d);
                    if(i>=20 && j<12)
                    {
                        _minMeeting=math.min(_minMeeting,d);
                        if(_shot==2 && d<1.1f && em.IsComponentEnabled<UnitMoveTarget>(e) &&
                            em.IsComponentEnabled<UnitMoveTarget>(Units[j])) _movingPairs++;
                    }
                }
                _maxHeightError=math.max(_maxHeightError,math.abs(p.y-BasinSurface.Height(p.xz)));
                if(i<12)
                {
                    if(_shot==1 && p.z>1.5f && p.z<12.5f)
                    {
                        if(_entry<0) _entry=_frame;
                        Entered[i]=true;
                        if(math.abs(p.x-2.5f)>.381f) _errors++;
                    }
                    if(_shot==1 && p.z>12.5f && Entered[i] && !Passed[i])
                    {
                        Passed[i]=true;
                        _exit=_frame;
                    }
                    if(_shot==3)
                    {
                        if (math.abs(p.z+10)<.2f && math.abs(p.x-2)<3.43f) _errors++;
                        if (p.z > -9.5f) Passed[i]=true;
                    }
                    if(_shot==4 && p.y>.15f && p.y<5.85f)
                    {
                        Passed[i]=true;
                        if(p.x< -3 || p.x>9) _errors++;
                    }
                }
                if (_shot==5 || (i>=12 && (i<20 || _shot!=2)) || _frame<6) continue;
                var n=em.GetComponentData<UnitNavigationState>(e);
                if(n.Owner!=e || n.Command==0 || (n.Count>0 && !_nav.OwnsRoute(n))) _errors++;
                if(n.Status==NavigationMoveStatus.Arrived && math.distance(n.Destination,p.xz)<.01f &&
                    !em.IsComponentEnabled<UnitMoveTarget>(e)) _arrived++;
                if(em.GetComponentData<UnitMovementProgress>(e).State==UnitMovementState.Waiting) waiting++;
            }
            _waiting=Math.Max(_waiting,waiting);
            if(waiting>0 && _blockedAt<0) _blockedAt=_frame;
            if(_nav.WallRoutes>_wall && _firstWall<0) _firstWall=_frame;
            if(_arrived==(_shot==2?16:12) && _finishedAt<0) _finishedAt=_frame;
        }

        private static void Summary()
        {
            Log($"{Plan.Name} frames={_frame} arrived={_arrived} completionFrame={_finishedAt} minGap={_minimum:F4} encounter={_minMeeting:F4} entered={Entered.Count(v=>v)} passed={Passed.Count(v=>v)} entryFrame={_entry} exitFrame={_exit} waitingFrame={_blockedAt} movingPairSamples={_movingPairs} peakWaiting={_waiting} wallSearches={_nav.WallSearches-_search} detours={_nav.WallRoutes-_wall} firstDetour={_firstWall} local={_recovery.SearchesStarted-_replans} retries={_recovery.RetryCount-_retry} heightError={_maxHeightError:F5} errors={_errors}");
            for(int i=0;i<(_shot==2?24:12);i++)
            {
                var n=Em.GetComponentData<UnitNavigationState>(Units[i]);
                Log($"  {i+1} {n.Status} command={n.Command} {Previous[i]} -> {n.Destination}");
            }
        }

        private static void Render(bool encode,string still)
        {
            var old=RenderTexture.active;
            try
            {
                _camera.targetTexture=_target;
                _camera.Render();
                RenderTexture.active=_target;
                _image.ReadPixels(new Rect(0,0,1920,1080),0,0,false);
                _image.Apply(false);
                if(encode && (!_clip.AddFrame(_image) || (_movie!=null && !_movie.AddFrame(_image))))
                    throw new IOException("Encoder rejected a frame.");
                if(still!=null) File.WriteAllBytes(Path.Combine(Folder,still+".jpg"),_image.EncodeToJPG(93));
            }
            finally { _camera.targetTexture=null; RenderTexture.active=old; }
        }

        private static void Close()
        {
            _clip?.Dispose();
            _movie?.Dispose();
            _clip=_movie=null;
            if (_target) _target.Release();
            if (_image) Object.Destroy(_image);
            Time.captureFramerate=0;
            SessionState.EraseString(Key);
        }

        private static void Finish()
        {
            Close();
            EditorApplication.ExitPlaymode();
        }
    }
}
