using System;
using System.Collections.Generic;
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
    public static class CombatTake
    {
        private const string Key = "Kestrel.FirstContact";
        private static string Folder => SessionState.GetString(Key,"");
        private static DroneEncounter _battle;
        private static World _world;
        private static Camera _camera;
        private static RenderTexture _rt;
        private static Texture2D _image;
        private static MediaEncoder _movie;
        private static int _seen, _frame, _green, _red, _lastDeath;
        private static readonly Dictionary<Entity,double> Last = new();
        private static readonly Dictionary<Entity,int> Health = new();
        private static readonly HashSet<Entity> Dead = new();
        private static readonly FlightPlan Approach = new("Contact", 4, default, new(2,0,6.6f),
            new(2,0,4), new(2,0,9.8f), new(45,-38,29), new(34,-53,20));
        private static readonly FlightPlan Exchange = new("Exchange", 22, default, default,
            Approach.LookOut, new(2,0,9.6f), Approach.Out, new(48,-112,22));

        static CombatTake()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode && Folder.Length>0)
                {
                    SessionState.EraseString(Key);
                    _movie?.Dispose();
                    _movie = null;
                    if (_rt) { _rt.Release(); Object.Destroy(_rt); }
                    if (_image) Object.Destroy(_image);
                    Time.captureFramerate = 0;
                }
                if (state == PlayModeStateChange.EnteredEditMode && SessionState.GetBool(Key+"Exit",false))
                {
                    SessionState.EraseBool(Key+"Exit");
                    EditorApplication.Exit(SessionState.GetInt(Key+"Code",1));
                }
            };
        }

        [MenuItem("PROJECTLEGION/Combat/Record first contact")]
        public static void Record() => Start(true);
        [MenuItem("PROJECTLEGION/Combat/Check encounter")]
        public static void Check() => Start(false);

        [MenuItem("PROJECTLEGION/Combat/Check focus orders")]
        public static void CheckFocus() => Start(false,true);

        [MenuItem("PROJECTLEGION/Combat/Check veterancy")]
        public static void CheckRanks() => Start(false,true,true);
        private static bool TestingRanks => SessionState.GetBool(Key+"Ranks",false);
        private static readonly Dictionary<Entity,int> Kills = new();
        private static readonly Dictionary<Entity,double> Ready = new();
        private static int _rankMask, _promotions;

        [MenuItem("PROJECTLEGION/Combat/Check mixed encounter")]
        public static void CheckMixed() => Start(false,true,false,true);
        private static readonly HashSet<Entity> Assault = new();
        private static readonly HashSet<Entity> Contacts = new();
        private static int _strikes, _meleePromotions;
        private static readonly Dictionary<Entity,float3> BeforeReturn = new();

        private static void Start(bool record, bool focus=false, bool ranks=false, bool mixed=false)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || PrefabStageUtility.GetCurrentPrefabStage()!=null)
                throw new InvalidOperationException("Return to Edit Mode first.");
            for (int i=0;i<SceneManager.sceneCount;i++)
                if (SceneManager.GetSceneAt(i).isDirty) throw new InvalidOperationException("Save changes first.");
            EditorSceneManager.OpenScene(mixed ? "Assets/Game/Scenes/FrontierOutpost_Mixed.unity" :
                "Assets/Game/Scenes/FrontierOutpost_Combat.unity");
            var path = Path.GetFullPath("../.utmp/Showcase/V10/"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            Directory.CreateDirectory(path);
            SessionState.SetString(Key,path);
            SessionState.SetBool(Key+"Exit",Application.isBatchMode);
            SessionState.SetInt(Key+"Code",1);
            SessionState.SetBool(Key+"Record",record);
            SessionState.SetBool(Key+"Focus",focus);
            SessionState.SetBool(Key+"Ranks",ranks);
            _battle = null;
            _seen = -1;
            Debug.Log("Combat: "+path);
            EditorApplication.EnterPlaymode();
        }

        private static void Require(bool valid, string reason)
        {
            if (!valid) throw new InvalidOperationException(reason);
        }

        private static void Log(string line) => File.AppendAllText(Path.Combine(Folder,"combat.txt"),line+"\n");

        private static void Begin()
        {
            _frame = _green = _red = _lastDeath = 0;
            Last.Clear(); Health.Clear(); Dead.Clear();
            Kills.Clear(); Ready.Clear(); Assault.Clear(); Contacts.Clear(); BeforeReturn.Clear();
            _strikes = _meleePromotions = 0;
            _rankMask = _promotions = 0;
            _camera = Camera.main;
            Object.FindFirstObjectByType<RtsCameraController>().enabled = false;
            Object.FindFirstObjectByType<RtsCameraInput>().enabled = false;
            Approach.Pose(_camera,0);
            _rt = new RenderTexture(1920,1080,24);
            _image = new Texture2D(1920,1080,TextureFormat.RGBA32,false);
            Time.captureFramerate = 30;
            if (SessionState.GetBool(Key+"Record",false))
                _movie = new MediaEncoder(Path.Combine(Folder,"FirstContact.mp4"),
                    new VideoTrackAttributes { width=1920, height=1080, frameRate=new MediaRational(30),
                        includeAlpha=false, bitRateMode=VideoBitrateMode.High });
            var em = _world.EntityManager;
            var units = _battle.Units;
            var table = em.GetComponentData<DroneRanks>(_battle.Stream);
            Require(_battle.combatConfig && table.Equals(_battle.combatConfig.Snapshot()),"Asset snapshot");
            Require(units.Length==20 && _battle.pulse.shader.isSupported,"Roster or shader");
            var selection = _world.GetOrCreateSystemManaged<UnitSelectionSystem>();
            selection.SelectBox(_camera,_camera.pixelRect,false);
            for (int i=0;i<20;i++)
            {
                var e = units[i];
                var c = em.GetComponentData<Combatant>(e);
                if (c.Melee) Assault.Add(e);
                table = c.Melee ? em.GetComponentData<AssaultRanks>(_battle.Stream).Table :
                    em.GetComponentData<DroneRanks>(_battle.Stream);
                Require(c.Hostile==(i>=12) && c.Health==table.Recruit.hp && c.Maximum==c.Health &&
                    c.Damage==table.Recruit.damage && c.Interval==table.Recruit.interval &&
                    c.Range==table.Range && c.SearchInterval==table.SearchInterval,"Deployment stats");
                Require(c.Hostile ? !em.HasComponent<UnitSelected>(e) : em.IsComponentEnabled<UnitSelected>(e),"Selection "+i);
                Health[e] = c.Health;
                Kills[e] = 0;
            }
            if (_battle.assaultConfig)
            {
                Log(_battle.robotModel && _battle.robotMaterial ? "Robert references resolved" :
                    "Simulation only: Robert render assets missing");
                Require(Assault.Count==6 && units.Take(12).Count(Assault.Contains)==4,"Robot deployment");
            }
            Log("12 selected / 8 hostile excluded");
            if (_movie == null) CheckSight(em, units[0]);
        }

        private static void SeedMelee(EntityManager em)
        {
            // Test-only starting progress. Damage and promotion still require real attacks.
            foreach (var e in Assault)
            {
                var state = em.GetComponentData<Combatant>(e);
                if (state.Hostile) continue;
                state.Kills = Kills[e] = em.GetComponentData<AssaultRanks>(_battle.Stream).Table.Veteran.kills-1;
                em.SetComponentData(e,state);
            }
        }

        private static void CheckSight(EntityManager em, Entity unit)
        {
            var combat = _world.GetExistingSystemManaged<DroneCombatSystem>();
            var pose = em.GetComponentData<LocalTransform>(unit);
            var state = em.GetComponentData<Combatant>(unit);
            pose.Rotation = quaternion.RotateY(math.PI * .5f);
            bool Open(float3 a, float3 b)
            {
                pose.Position = a - math.rotate(pose.Rotation, state.CoreLocal * pose.Scale);
                bool clear = combat.SightLine(pose, state, b, out var muzzle, out var impact);
                Require(math.distance(muzzle, pose.Position + math.rotate(pose.Rotation,
                    state.MuzzleLocal * pose.Scale)) < .001f && math.distance(impact,b)<.001f, "Hardpoint");
                return clear;
            }

            Require(Open(new float3(2,.7f,3),new float3(2,.7f,10)), "C1 road");
            foreach (string name in new[] { "Barracks", "Landscape_rock_001" })
            {
                var box = combat.Cover.First(c=>c.name==name);
                float3 center = box.bounds.center;
                float3 span = box.transform.right * (box.size.x * math.abs(box.transform.lossyScale.x)*.5f+.45f);
                Require(2*math.length(span)<state.Range && !Open(center-span,center+span),name);
                Log($"Blocked {name} span={2*math.length(span):F2}");
            }
            Require(!combat.Cover.Any(c=>c.name is "Scree" or "pipe" or "box_001"),"Decoration");
            Require(Open(new float3(3,1.7f,24),new float3(3,5.7f,32)), "C4 ramp");
            Require(!Open(new float3(-14,.7f,21),new float3(-14,6.7f,28)), "C4 cliff");
            Log($"Sight checks passed. Cover={combat.Cover.Length} scale={pose.Scale} local muzzle={state.MuzzleLocal} core={state.CoreLocal}");
        }

        private static void Move(Vector3 goal) => Object.FindFirstObjectByType<RtsMoveCommandInput>().Submit(
            _world.GetExistingSystemManaged<UnitMoveCommandSystem>(),goal);

        private static void SeedRanks(EntityManager em, Entity[] units)
        {
            var ranks = em.GetComponentData<DroneRanks>(_battle.Stream);
            Require(ranks.For(0)==0,"Initial rank");
            for (byte i=1; i<=3; i++)
            {
                int threshold = ranks.Stats(i).kills;
                Require(ranks.For(threshold-1)==i-1 && ranks.For(threshold)==i,"Threshold "+i);
            }
            // Exercise a damaged copy only, leaving the actual deployment unchanged.
            var probe = em.GetComponentData<Combatant>(units[0]);
            probe.Health=Math.Max(1,probe.Health/2);
            probe.NextShot=42;
            for (byte rank=0; rank<=3; rank++)
            {
                var step = ranks.Stats(rank);
                int expectedHP = Math.Max(1,step.hp-(probe.Maximum-probe.Health));
                ranks.Apply(ref probe,step.kills,1);
                ranks.Apply(ref probe,step.kills,2);
                Require(probe.Maximum==step.hp && probe.Damage==step.damage &&
                    probe.Interval==step.interval && probe.NextShot==42 &&
                    probe.Health==expectedHP && probe.PromotedAt==(rank==0 ? 0 : 1),"Rank stats "+rank);
                Log($"Rank {rank}: {probe.Health}/{probe.Maximum} damage={probe.Damage} interval={probe.Interval}");
            }
            int[] seeds = {ranks.Veteran.kills-1,ranks.Elite.kills-1,ranks.Ace.kills-1};
            for (int i=0;i<units.Length;i++)
            {
                var e = units[i];
                var state = em.GetComponentData<Combatant>(e);
                Kills[e] = i<12 ? seeds[i%3] : i==13 ? ranks.Ace.kills : 0;
                ranks.Apply(ref state,Kills[e],0);
                em.SetComponentData(e,state);
                Health[e] = state.Health;
            }
            Log($"Editor test only: friendly starting kills {string.Join("/",seeds)}, enemy #14 Ace");
        }

        private static void CheckOrders()
        {
            var em = _world.EntityManager;
            var units = _battle.Units;
            var select = _world.GetExistingSystemManaged<UnitSelectionSystem>();
            var commands = _world.GetExistingSystemManaged<UnitMoveCommandSystem>();
            Ray RayAt(Entity e)
            {
                Vector3 core = em.GetComponentData<LocalTransform>(e).TransformPoint(em.GetComponentData<Combatant>(e).CoreLocal);
                return new Ray(_camera.transform.position,(core-_camera.transform.position).normalized);
            }
            bool AllFocus(Entity target) => units.Take(12).Where(e=>em.HasComponent<Combatant>(e))
                .All(e=>em.GetComponentData<Combatant>(e).Focus==target);
            var hud = _battle.GetComponent<CombatHud>();
            void InspectRow()
            {
                var min = new Vector2(float.MaxValue,float.MaxValue);
                var max = new Vector2(float.MinValue,float.MinValue);
                for (int i=12; i<20; i++)
                {
                    Vector2 p = _camera.WorldToScreenPoint(em.GetComponentData<LocalTransform>(units[i]).Position);
                    min = Vector2.Min(min,p);
                    max = Vector2.Max(max,p);
                }
                select.SelectBox(_camera,Rect.MinMaxRect(min.x-2,min.y-2,max.x+2,max.y+2),false);
            }
            if (_frame==1)
            {
                Require(hud.Count==12 && hud.Primary==units[0] && select.Inspection.Count==0,"Mixed box");
                hud.Choose(6);
            }
            if (_frame==2)
            {
                Require(hud.Primary==units[6] && hud.Count==12,"Friendly primary");
                Require(PrototypeInputGate.PointerBlocked(new Vector2(Screen.width/2f,5)), "HUD gate");
                select.SelectSingle(RayAt(units[0]),500,false);
                select.SelectSingle(RayAt(units[1]),500,true);
                select.SelectSingle(RayAt(units[12]),500,true);
                Require(units.Take(12).Count(e=>em.IsComponentEnabled<UnitSelected>(e))==2,"Shift");
                select.SelectSingle(RayAt(units[12]),500,false);
                Require(select.Inspection.Count==1 && select.Inspection[0]==units[12] && !commands.HasRecipients,"Inspect");
            }
            if (_frame==3) InspectRow();
            if (_frame==4)
            {
                Require(hud.Count==8 && hud.Primary==units[12] && !commands.HasRecipients,"Hostile box");
                hud.Choose(3);
            }
            if (_frame==5)
            {
                Require(hud.Primary==units[15] && hud.Count==8 && !commands.HasRecipients,"Hostile primary");
                select.SelectBox(_camera,_camera.pixelRect,false);
                commands.Focus(select.Pick(RayAt(units[13]),500),1.65f);
                select.Clear();
            }
            if (TestingRanks && _frame==6) SeedRanks(em,units);
            if (TestingRanks && _frame==9)
            {
                Require(hud.Primary==units[2],"Automatic veteran priority");
                hud.Choose(0);
            }
            if (TestingRanks && _frame==11) Require(hud.Primary==units[0],"Manual priority");
            if (TestingRanks && _frame==16)
            {
                Require(hud.Primary==units[13],"Hostile veteran priority");
                hud.Choose(0);
            }
            if (_frame==8)
            {
                Require(AllFocus(units[13]),"Selection changed orders");
                select.SelectBox(_camera,_camera.pixelRect,false);
                commands.Focus(units[14],1.65f);
            }
            if (_frame==11)
            {
                Require(AllFocus(units[14]),"Replace");
                _battle.CollectFocus(em);
                Require(_battle.Marked(units[14]) && !_battle.Marked(units[13]),"Retarget marker");
                Move(Approach.Goal);
            }
            if (_frame==14)
            {
                Require(AllFocus(Entity.Null),"Cancel");
                _battle.CollectFocus(em);
                Require(!_battle.Marked(units[14]),"Cancel marker");
                commands.Focus(units[12],1.65f);
                InspectRow();
            }
            if (_frame==17)
            {
                Require(AllFocus(units[12]),"Focus lost");
                if (Assault.Count>0) SeedMelee(em);
            }
            if (Dead.Contains(units[12]) && !commands.HasRecipients && hud.Primary!=units[12])
            {
                Require(units.Take(12).Where(e=>em.HasComponent<Combatant>(e)).All(e=>
                    em.GetComponentData<Combatant>(e).Automatic || em.GetComponentData<Combatant>(e).Focus==Entity.Null),"Dead focus");
                Require(hud.Count==7 && hud.Primary==units[13] && select.Inspection.Count==7,"Primary fallback");
                Log($"Inspected focus destroyed and orders cleared at {_frame}");
                select.SelectBox(_camera,_camera.pixelRect,false);
            }
            if (_frame==779) Require(Dead.Contains(units[12]) && commands.HasRecipients,"Focus cleanup");
        }

        private static void CheckIndicators(EntityManager em, double now)
        {
            _battle.Gather(_camera);
            int living=0, selected=0, firing=0;
            foreach (var e in _battle.Units)
            {
                if (Dead.Contains(e)) continue;
                living++;
                if (em.HasComponent<UnitSelected>(e) && em.IsComponentEnabled<UnitSelected>(e)) selected++;
                if (!Assault.Contains(e) && Last.TryGetValue(e,out double shot) && now < shot + _battle.firingSeconds) firing++;
            }
            Require(_battle.Footprints==living && _battle.SelectedCount==selected &&
                _battle.InspectedCount==_world.GetExistingSystemManaged<UnitSelectionSystem>().Inspection.Count,
                "Ground indicators");
            Require(_battle.FlashCount==firing, "Signal lifetime");
            if (TestingRanks && (_frame==17 || _frame==779))
            {
                var cue = _battle.GetComponents<AudioSource>().FirstOrDefault(s=>s.clip && s.clip.name.StartsWith("Promotion "));
                if (_frame==17) Require(!cue,"Unexpected preview chime");
                else if (_battle.promotionVolume>0)
                {
                    Require(cue && cue.clip.samples>0,"Missing promotion cue");
                    Log("Last promotion cue: "+cue.clip.name);
                }
            }
            if (!TestingRanks && (_frame==1 || _frame==4 || _frame==90))
            {
                var old = _camera.targetTexture;
                try { _camera.targetTexture=_rt; _camera.Render(); }
                finally { _camera.targetTexture=old; }
                Log($"Indicators {_frame}: small={living} selected={selected} inspected={_battle.InspectedCount} firing={firing}");
            }
        }

        private static void Observe()
        {
            var em = _world.EntityManager;
            double now = _world.Time.ElapsedTime;
            var ranks = em.GetComponentData<DroneRanks>(_battle.Stream);
            ulong previous = 0;
            var lethal = new Dictionary<Entity,Entity>();
            foreach (var hit in em.GetBuffer<PulseEvent>(_battle.Stream,true))
            {
                Require(Assault.Contains(hit.Source)==hit.Melee,"Attack type");
                ranks = hit.Melee ? em.GetComponentData<AssaultRanks>(_battle.Stream).Table :
                    em.GetComponentData<DroneRanks>(_battle.Stream);
                if (hit.Destroyed)
                {
                    Require(Dead.Add(hit.Target) && Health[hit.Target]==0,"Duplicate/early death");
                    Require(lethal[hit.Target]==hit.Source,"Last hit attribution");
                    byte before = ranks.For(Kills[hit.Source]);
                    byte after = ranks.For(++Kills[hit.Source]);
                    if (after != before && Health[hit.Source]>0)
                    {
                        Health[hit.Source] = Math.Max(1, Health[hit.Source] + ranks.Stats(after).hp - ranks.Stats(before).hp);
                        _promotions++;
                        if (hit.Melee) _meleePromotions++;
                        Log($"Promotion frame={_frame} shooter={hit.ShooterId} rank={after} kills={Kills[hit.Source]}");
                    }
                    Log($"frame={_frame} death={hit.Target.Index} hostile={!hit.Hostile}");
                    _lastDeath = _frame;
                    continue;
                }
                if (SessionState.GetBool(Key+"Focus",false) && !hit.Hostile && !Dead.Contains(_battle.Units[12]))
                    Require(hit.Target==_battle.Units[12],"Automatic fire overrode focus");
                Require(!Dead.Contains(hit.Target) && !Dead.Contains(hit.Source),"Stale target");
                Require(Array.IndexOf(_battle.Units,hit.Target)>=12 != hit.Hostile,"Friendly fire");
                Require(hit.CenterDistance<=ranks.Range+.0001f,"Range");
                if (hit.Melee)
                {
                    _strikes++;
                    if (hit.Target==_battle.Units[12] && Contacts.Add(hit.Source))
                        Log($"Contact #{hit.ShooterId} frame={_frame} distance={hit.CenterDistance:F2}");
                }
                Require(hit.ShooterId>previous,"Shot order");
                previous=hit.ShooterId;
                var stats = ranks.Stats(hit.Rank);
                Require(hit.Rank==ranks.For(Kills[hit.Source]) && hit.Damage==stats.damage,"Shot stats");
                _rankMask |= 1<<hit.Rank;
                Require(!Ready.TryGetValue(hit.Source,out double deadline) || now>=deadline-.0001,"Cooldown");
                Ready[hit.Source]=now+stats.interval;
                Last[hit.Source]=now;
                if (Health[hit.Target]>0 && Health[hit.Target]<=hit.Damage) lethal.Add(hit.Target,hit.Source);
                Health[hit.Target]=Math.Max(0,Health[hit.Target]-hit.Damage);
                if (hit.Hostile) _red++; else _green++;
            }
            foreach (var e in _battle.Units)
            {
                if (Dead.Contains(e))
                    Require(!em.HasComponent<UnitTag>(e) && !em.HasComponent<LocalTransform>(e) &&
                        !em.HasComponent<Combatant>(e),"Dead blocker");
                else
                {
                    var c = em.GetComponentData<Combatant>(e);
                    ranks = c.Melee ? em.GetComponentData<AssaultRanks>(_battle.Stream).Table :
                        em.GetComponentData<DroneRanks>(_battle.Stream);
                    var stats = ranks.Stats(c.Rank);
                    Require(c.Health==Health[e] && c.Maximum==stats.hp,"Damage ledger");
                    Require(c.Kills==Kills[e] && c.Rank==ranks.For(Kills[e]) &&
                        c.Interval==stats.interval && c.Damage==stats.damage,"Veterancy ledger");
                }
            }
        }

        private static void Tick()
        {
            if (!EditorApplication.isPlaying || Folder.Length==0 || Time.frameCount==_seen) return;
            try
            {
                if (!_battle)
                {
                    Require(Time.time<30,"Initialization timeout");
                    if (Time.time<2) return;
                    _world=World.DefaultGameObjectInjectionWorld;
                    var b=Object.FindFirstObjectByType<DroneEncounter>();
                    if (!b || b.Units==null || !_world.GetExistingSystemManaged<UnitNavigationSystem>().GridReady) return;
                    _battle=b;
                    Begin();
                }
                if (_frame>0) Require(_seen+1==Time.frameCount,"Frame discontinuity");
                _seen=Time.frameCount;
                if (_frame<Approach.Frames) Approach.Pose(_camera,(float)_frame/Approach.Frames);
                else Exchange.Pose(_camera,(float)(_frame-Approach.Frames)/Exchange.Frames);
                if (SessionState.GetBool(Key+"Focus",false)) CheckOrders();
                if (_frame==40 && Assault.Count>0)
                {
                    var manager = _world.EntityManager;
                    var slots = Assault.Where(e=>!manager.GetComponentData<Combatant>(e).Hostile)
                        .Select(e=>manager.GetComponentData<UnitMoveTarget>(e).DestinationXZ).ToArray();
                    float diameter = 2*_world.GetExistingSystemManaged<UnitMovementSystem>().CollisionRadius;
                    for (int i=0;i<slots.Length;i++)
                        for (int j=0;j<i;j++)
                            Require(math.distance(slots[i],slots[j])>=diameter,"Overlapping approach slots");
                }
                if (_frame==18 && !SessionState.GetBool(Key+"Focus",false)) Move(Approach.Goal);
                if (_frame==65)
                {
                    Require(_battle.Units.Take(12).All(e=>_world.EntityManager.GetComponentData<LocalTransform>(e).Position.z>0),"Approach");
                    Log("12/12 advanced");
                }
                Observe();
                if (SessionState.GetBool(Key+"Focus",false)) CheckIndicators(_world.EntityManager,_world.Time.ElapsedTime);
                if (_movie!=null) Capture();
                if (++_frame<780) return;
                if (_frame==780)
                {
                    Log($"green={_green} red={_red} deaths={Dead.Count} last={_lastDeath} participants={Last.Count}");
                    Log($"promotions={_promotions} firingRankMask={_rankMask}");
                    if (_battle.assaultConfig)
                    {
                        Log($"Melee hits={_strikes} focus attackers={Contacts.Count} promotions={_meleePromotions}");
                        foreach (var unit in Assault)
                            if (!Dead.Contains(unit) && !_world.EntityManager.GetComponentData<Combatant>(unit).Hostile)
                                BeforeReturn[unit]=_world.EntityManager.GetComponentData<LocalTransform>(unit).Position;
                        Require(Contacts.Count>=2 && _meleePromotions>0 && _green+_red>_strikes,"Mixed engagement");
                    }
                    if (TestingRanks) Require(_promotions>0 && _rankMask==15,"Rank coverage");
                    Require(_red>0 && _green>0 && Dead.Count>0,"Incomplete exchange");
                    Move(new Vector3(2,0,0));
                }
                if (_frame<840) return;
                var em=_world.EntityManager;
                var survivors=_battle.Units.Take(12).Where(e=>!Dead.Contains(e)).ToArray();
                int returned=survivors.Count(e=>em.GetComponentData<LocalTransform>(e).Position.z<4);
                Log($"returned={returned}/{survivors.Length} enemies={20-Dead.Count-survivors.Length}");
                Require(returned>0,"Survivor command");
                if (BeforeReturn.Count>0)
                {
                    int moved=BeforeReturn.Count(pair=>em.HasComponent<Combatant>(pair.Key) &&
                        em.GetComponentData<LocalTransform>(pair.Key).Position.z < pair.Value.z-.5f);
                    Log($"Robots moving back={moved}/{BeforeReturn.Count}");
                    Require(moved>0,"Robot return order");
                }
                Log("PASS");
                SessionState.SetInt(Key+"Code",0);
                EditorApplication.ExitPlaymode();
            }
            catch (Exception ex)
            {
                Log(ex.ToString());
                Debug.LogException(ex);
                _seen = Time.frameCount;
                EditorApplication.ExitPlaymode();
            }
        }

        private static void Capture()
        {
            if (_frame>=780) return;
            var old=RenderTexture.active;
            try
            {
                _camera.targetTexture=_rt;
                _camera.Render();
                RenderTexture.active=_rt;
                _image.ReadPixels(new Rect(0,0,1920,1080),0,0,false);
                _image.Apply(false);
                if (_movie!=null) Require(_movie.AddFrame(_image),"Encoder");
                if (_frame%90==0 || (_lastDeath>0 && _frame==_lastDeath+5))
                    File.WriteAllBytes(Path.Combine(Folder,$"capture{_frame:D3}.jpg"),_image.EncodeToJPG(94));
            }
            finally { _camera.targetTexture=null; RenderTexture.active=old; }
        }
    }
}
