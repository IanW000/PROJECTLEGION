using System.Collections.Generic;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ProjectLegion.Showcase.Editor")]

namespace ProjectLegion.Showcase
{
    [RequireComponent(typeof(ShowcaseStage))]
    public sealed partial class DroneEncounter : MonoBehaviour
    {
        public Material enemyHull, enemySignal, pulse;
        [Tooltip("Edit the asset in Edit Mode. Changes apply at the next deployment.")]
        public DroneCombatConfig combatConfig;

        [Header("Optional mixed deployment")]
        public DroneCombatConfig assaultConfig;
        public GameObject robotModel;
        public Material robotMaterial;
        private AssaultView _robots;

        [Header("Optional combined arms")]
        public MissileTankConfig tankConfig;
        public GameObject tankPrefab;
        public Material tankHull;
        private TankView _tanks;

        [Header("Optional air support")]
        public GunshipConfig gunshipConfig;
        public GameObject gunshipPrefab;
        private GunshipView _gunships;

        [Header("Optional heavy walker")]
        public TitanConfig titanConfig;
        [SerializeField] private bool kestrelMission;
        private MissionHud _mission;
        private TitanView _walker;
        private TitanStats _heavy;
        private readonly List<BoxCollider> _gate = new(2);

        private void Awake()
        {
            if (kestrelMission) _mission=gameObject.AddComponent<MissionHud>();
            if (!titanConfig) return;
            // A 2.2 m service lane aligned with the 1 m grid. Keep the middle cell free.
            for (int side=-1;side<=1;side+=2)
            {
                var barrier=GameObject.CreatePrimitive(PrimitiveType.Cube);
                barrier.name="Service lane armor";
                barrier.transform.SetParent(transform,false);
                barrier.transform.position=new Vector3(2.5f+side*1.6f,.78f,-13.5f);
                barrier.transform.localScale=new Vector3(1,1.56f,7);
                barrier.layer=2;
                barrier.GetComponent<MeshRenderer>().sharedMaterial=tankHull;
                _gate.Add(barrier.GetComponent<BoxCollider>());
            }
        }

        [Header("Combat presentation")]
        [Min(.05f)] public float tracerTime = .18f, burstTime = .65f;
        [Tooltip("Mesh-local offset in half-extents from the Beacon centre. +Z is forward.")]
        public Vector3 muzzle = new(0, .05f, .88f);
        [Range(0, .5f)] public float fireVolume = .09f, impactVolume = .045f, burstVolume = .19f;
        [Range(0,.5f)] public float promotionVolume = .16f;
        [Range(.1f,.6f)] public float firingSeconds = .30f;
        private const int SignalSubmesh = 1; // BeaconDrone prefab: Squad, Signals.
        private static readonly Color Friendly = new Color32(112,255,135,255);
        private static readonly Color Hostile = new Color32(255,60,30,255);
        private static readonly Color FriendlyLine = Friendly.linear * new Color(1,1,1,.82f);
        private static readonly Color HostileLine = Hostile.linear * new Color(1,1,1,.82f);
        private Material _friendlyRing, _hostileRing;
        private ShowcaseStage _stage;
        private UnitSelectionSystem _selection;
        private Matrix4x4[] _selected, _inspected, _shooters;
        private readonly Dictionary<Entity,double> _flashUntil = new(20);
        internal int SelectedCount { get; private set; }
        internal int InspectedCount { get; private set; }
        internal int FlashCount { get; private set; }
        internal int Footprints { get; private set; }
        private PulseAudio _audio;
        public Entity[] Units { get; private set; }
        public Entity Stream { get; private set; }
        private World _world;
        private Mesh _mesh;
        private CombatHud _hud;
        private UnitMovementSystem _movement;
        private readonly HashSet<Entity> _focused = new(12);
        private static readonly Vector3[] Circle = BuildCircle();

        private static Vector3[] BuildCircle()
        {
            var points = new Vector3[32];
            for (int i=0; i<points.Length; i++)
            {
                float angle = 2*Mathf.PI*i/points.Length;
                points[i] = new Vector3(Mathf.Cos(angle),0,Mathf.Sin(angle));
            }
            return points;
        }
        private double _last = -1;
        private readonly List<(PulseEvent hit, double start)> _active = new(48);
        private readonly List<Vector3> _vertices = new(2048);
        private readonly List<Color> _colors = new(2048);
        private readonly List<int> _indices = new(3072);
        private Vector3 _right, _up, _forward;

        internal void Deploy(World world, Entity[] friends)
        {
            if (!combatConfig)
            {
                Debug.LogError("Assign a DroneCombatConfig before deploying this encounter.", this);
                GetComponent<ShowcaseStage>().enabled = false;
                return;
            }
            var ranks = combatConfig.Snapshot();
            if (titanConfig) _heavy=titanConfig.WalkerSnapshot();
            var airStats = gunshipConfig ? gunshipConfig.FlightSnapshot() : default;
            if (gunshipConfig) _gunships = new GunshipView(gunshipPrefab,tankHull);
            var tankStats = tankConfig ? tankConfig.TankSnapshot() : default;
            if (tankConfig) _tanks = new TankView(tankPrefab,tankHull);
            var assault = assaultConfig ? assaultConfig.Snapshot() : default;
            if (assaultConfig)
            {
                assault.Range = Mathf.Clamp(assault.Range,1,2);
                _robots = new AssaultView(robotModel,robotMaterial);
            }
            _world = world;
            var stage = _stage = GetComponent<ShowcaseStage>();
            _selection = world.GetOrCreateSystemManaged<UnitSelectionSystem>();
            _friendlyRing = new Material(stage.visibility);
            _friendlyRing.SetColor("_Ring", Friendly);
            _hostileRing = new Material(stage.visibility);
            _hostileRing.SetColor("_Ring", Hostile);
            var bounds = stage.drone.bounds;
            var cover = new List<BoxCollider>();
            // The existing visibility list also contains trim, lights, cargo and scree.
            foreach (var filter in stage.scenery)
            {
                if (!filter || !filter.TryGetComponent<BoxCollider>(out var box) || box.isTrigger) continue;
                string label = filter.name;
                if (label is "Headquarters" or "Barracks" or "Power_plant" or "SatelliteDish" ||
                    label.StartsWith("Landscape_rock_", System.StringComparison.Ordinal) ||
                    label.StartsWith("Ridge outcrop ", System.StringComparison.Ordinal) ||
                    (label == "Flat_Rock_01" && box.bounds.size.y >= .45f))
                    cover.Add(box);
            }
            var combat = world.GetExistingSystemManaged<DroneCombatSystem>();
            cover.AddRange(_gate);
            combat.Cover = cover.ToArray();
            if (gunshipConfig) combat.CacheAirCover();
            _audio = new PulseAudio(gameObject);
            var em = world.EntityManager;
            _mesh = new Mesh { name = "Pulse and status batch" };
            _mesh.MarkDynamic();
            Units = new Entity[friends.Length + 8];
            _selected = new Matrix4x4[friends.Length];
            _inspected = new Matrix4x4[Units.Length - friends.Length];
            _shooters = new Matrix4x4[Units.Length];
            friends.CopyTo(Units, 0);
            for (int i = 0; i < 8; i++)
            {
                var e = em.Instantiate(friends[i]);
                Units[i + friends.Length] = e;
                em.RemoveComponent<UnitSelected>(e);
                em.SetComponentData(e, new UnitId { Value = (ulong)(friends.Length + i + 1) });
                var pose = em.GetComponentData<LocalTransform>(e);
                pose.Position = new float3(2 + (i % 4 - 1.5f) * 1.8f, 0, 12 + i / 4 * 1.8f);
                pose.Rotation = quaternion.RotateY(math.PI);
                em.SetComponentData(e, pose);
                DronePaint.Apply(em, e, enemyHull, enemySignal);
            }
            for (int i = 0; i < Units.Length; i++)
            {
                var unit = Units[i];
                int row = i - friends.Length;
                bool titan = titanConfig && i==8;
                bool tank = tankConfig && (i==0 || i==3 || row==6);
                bool melee = assaultConfig && (row >= (tankConfig ? -3 : -4) && row < 0 || row == 0 || row == 3);
                bool airborne = gunshipConfig && (i==4 || i==7);
                var table = titan ? _heavy.Ranks : airborne ? airStats.Ranks : tank ? tankStats.Ranks : melee ? assault : ranks;
                var recruit = table.Recruit;
                var core = (float3)bounds.center;
                if (melee)
                {
                    core = new float3(0,.95f,0) / em.GetComponentData<LocalTransform>(unit).Scale;
                    _robots.Add(em,unit,row >= 0);
                }
                var port = melee ? core : (float3)(bounds.center + Vector3.Scale(bounds.extents,muzzle));
                if (tank)
                {
                    float scale = em.GetComponentData<LocalTransform>(unit).Scale;
                    core = new float3(0,.32f,0)/scale;
                    port = new float3(.132f,.54f,.22f)/scale;
                    _tanks.Add(em,unit);
                }
                if (titan)
                {
                    DronePaint.HideBeacon(em,unit);
                    em.RemoveComponent<SquadNavigation>(unit);
                    em.RemoveComponent<UnitNavigationState>(unit);
                    em.SetComponentEnabled<UnitMoveTarget>(unit,false);
                    var pose=em.GetComponentData<LocalTransform>(unit);
                    // Forward of the last infantry row (z = -1.35), outside combined radii.
                    pose.Position=new float3(4.5f,0,.75f);
                    em.SetComponentData(unit,pose);
                    em.AddComponentData(unit,new TitanWalker { Center=pose.Position.xz, Radius=_heavy.Radius });
                    em.AddBuffer<TitanStep>(unit);
                    core=new float3(0,1.8f,0)/pose.Scale;
                    port=TitanView.Muzzle/pose.Scale;
                    _walker=new TitanView(tankPrefab,tankHull,unit,row>=0);
                }
                if (airborne)
                {
                    _gunships.Add(em,unit,airStats);
                    core = float3.zero;
                    port = new float3(.28f,-.10f,.58f)/em.GetComponentData<LocalTransform>(unit).Scale;
                }
                em.AddComponentData(unit, new Combatant { Hostile = row >= 0, Melee = melee, Tank = tank, Air = airborne, Titan = titan,
                    CoreLocal = core, MuzzleLocal = port,
                    Health = recruit.hp, Maximum = recruit.hp, Damage = recruit.damage, Range = table.Range,
                    Interval = recruit.interval, SearchInterval = table.SearchInterval,
                    NextSearch = world.Time.ElapsedTime + (i * 7 % Units.Length) * table.SearchInterval / Units.Length });
            }
            Stream = em.CreateEntity();
            if (titanConfig) em.AddComponentData(Stream,_heavy);
            if (gunshipConfig) em.AddComponentData(Stream,airStats);
            if (assaultConfig) em.AddComponentData(Stream,new AssaultRanks { Table = assault });
            if (tankConfig)
            {
                em.AddComponentData(Stream,tankStats);
                em.AddBuffer<MissileFlight>(Stream);
            }
            em.AddComponentData(Stream, ranks);
            em.AddBuffer<PulseEvent>(Stream);
            _movement = world.GetExistingSystemManaged<UnitMovementSystem>();
            _hud = gameObject.AddComponent<CombatHud>();
            _hud.Bind(world, Units);
            if (_mission) _mission.Deploy(world,Stream,Units);
        }

        private void LateUpdate()
        {
            if (_walker!=null && _world.IsCreated) _walker.Draw(_world.EntityManager);
            if (_gunships != null && _world.IsCreated) _gunships.Draw(_world.EntityManager,(float)_world.Time.ElapsedTime);
            if (_tanks != null && _world.IsCreated) _tanks.Draw(_world.EntityManager);
            if (_robots != null && _world.IsCreated) _robots.Update(_world.EntityManager,_world.Time.ElapsedTime);
        }

        private void OnDestroy()
        {
            _robots?.Release();
            _walker?.Release();
            _gunships?.Release();
            _tanks?.Release();
            _audio?.Release();
            if (_mesh) Destroy(_mesh);
            if (_friendlyRing) Destroy(_friendlyRing);
            if (_hostileRing) Destroy(_hostileRing);
            if (_world == null || !_world.IsCreated) return;
            var em = _world.EntityManager;
            if (em.Exists(Stream)) em.DestroyEntity(Stream);
        }

        internal void Gather(Camera camera)
        {
            var em = _world.EntityManager;
            double now = _world.Time.ElapsedTime;
            double previous = _last;
            if (now != _last)
            {
                foreach (var hit in em.GetBuffer<PulseEvent>(Stream, true))
                {
                    if (hit.Phase==MissilePhase.Splash && !hit.Destroyed) continue;
                    _active.Add((hit, now));
                    if (hit.Destroyed)
                    {
                        if (_walker!=null && hit.Target==Units[8]) _audio.Charge(false,0);
                        _audio.Trigger(3,now,burstVolume);
                    }
                    else if (hit.Phase==MissilePhase.Burst) _audio.Trigger(3,now,burstVolume*.7f);
                    else if (hit.Phase==MissilePhase.Launch) _audio.Trigger(1,now,fireVolume);
                    else if (hit.Titan) _audio.Trigger(5,now,burstVolume);
                    else if (hit.Air) _audio.Trigger(2,now,impactVolume*1.4f);
                    else if (hit.Melee)
                    {
                        _robots?.Strike(hit.Source,now);
                        _audio.Trigger(2,now,impactVolume*1.5f);
                    }
                    else
                    {
                        _flashUntil[hit.Source] = now + firingSeconds;
                        _audio.Trigger(hit.Hostile ? 1 : 0,now,fireVolume);
                        _audio.Trigger(2,now,impactVolume);
                    }
                }
                _last = now;
            }
            _right = camera.transform.right;
            _up = camera.transform.up;
            _forward = camera.transform.forward;
            _vertices.Clear();
            _colors.Clear();
            _indices.Clear();
            if (_tanks!=null)
                foreach (var flight in em.GetBuffer<MissileFlight>(Stream,true)) DrawFlight(flight);
            for (int i = _active.Count - 1; i >= 0; --i)
            {
                var (hit, start) = _active[i];
                float t = (float)(now - start) / (hit.Destroyed || hit.Phase==MissilePhase.Burst ? burstTime : tracerTime);
                if (t >= 1) { _active.RemoveAt(i); continue; }
                Vector3 a = hit.From;
                Vector3 b = hit.To;
                Color tint = hit.Hostile ? new Color(1,.085f,.008f) : new Color(.04f,1,.52f);
                if (hit.Phase==MissilePhase.Launch) { Star(a,.36f*(1-t),Color.white); continue; }
                if (hit.Phase==MissilePhase.Burst) { DrawBurst(hit,t); continue; }
                if (!hit.Destroyed)
                {
                    float fade = 1-t;
                    Vector3 tail = Vector3.Lerp(a,b,t*t);
                    // Use the rank at emission even if this hit promotes or outlives its source.
                    float power = 1 + .18f*hit.Rank;
                    tint = Color.Lerp(tint, Color.white, .055f*hit.Rank);
                    if (hit.Titan)
                    {
                        var ion=Color.Lerp(new Color(.05f,.65f,1),new Color(.8f,.28f,1),hit.Rank/3f);
                        Line(a,b,.46f*power*fade,ion);
                        Line(a,b,.18f*fade,Color.white);
                        Star(a,.84f*power*fade,Color.white);
                        Star(b,1.42f*power*fade,ion);
                        Star(b,.8f*fade,Color.white);
                        Ring(b,.45f+t*1.15f,new Color(ion.r,ion.g,ion.b,fade),true);
                        continue;
                    }
                    if (hit.Air)
                    {
                        // The visual tracer follows a resolved ECS hit, never a second damage timer.
                        var hot = Color.Lerp(new Color(1,.42f,.06f),new Color(1,.94f,.25f),hit.Rank/3f);
                        var tip = Vector3.Lerp(a,b,Mathf.Min(1,t*1.55f));
                        var tracerRear = Vector3.Lerp(a,b,Mathf.Max(0,t*1.55f-.23f));
                        Line(tracerRear,tip,.073f*power,hot);
                        Line(tracerRear,tip,.029f*power,Color.white);
                        if (t<.45f) Star(a,.29f*power*(1-t/.45f),hot);
                        if (t>.5f) Star(b,.66f*power*fade,hot);
                        if (hit.Rank>=2) Star(tip,.14f*power,Color.white);
                        if (hit.Rank==3 && t>.55f) Star(b,.88f*fade,Color.white);
                        continue;
                    }
                    if (hit.Melee)
                    {
                        var side = Vector3.Cross(Vector3.up,b-a).normalized;
                        var lastPoint = a;
                        for (int j=1; j<=8; j++)
                        {
                            float u = j/8f;
                            var point = Vector3.Lerp(a,b,u) + Mathf.Sin(u*Mathf.PI) *
                                (side*(.55f-t) + Vector3.up*.36f);
                            Line(lastPoint,point,.105f*power*fade,tint);
                            Line(lastPoint,point,.042f*fade,Color.white);
                            lastPoint = point;
                        }
                        Star(b,.48f*power*fade,Color.white);
                        continue;
                    }
                    if (hit.Rank >= 2)
                    {
                        Vector3 side = Vector3.Cross(_forward,b-a).normalized;
                        Line(tail,b,.16f,new Color(tint.r,tint.g,tint.b,.20f*fade));
                        Line(tail,b,.026f*fade,Color.white);
                        Star(a,.37f*fade*fade,Color.white);
                        if (hit.Rank == 3)
                        {
                            // Twin converging rails around a hot central pulse.
                            Vector3 mid = (tail+b)*.5f;
                            for (int sign=-1; sign<=1; sign+=2)
                            {
                                Vector3 bend = mid+side*(sign*.17f*fade);
                                Line(tail,bend,.026f*fade,tint);
                                Line(bend,b,.026f*fade,tint);
                                Star(Vector3.Lerp(tail,bend,t),.12f*fade,Color.white);
                            }
                            Star(b,.64f*fade,new Color(1,.64f,.10f));
                        }
                    }
                    Line(tail,b,.105f*power,new Color(tint.r,tint.g,tint.b,.32f*fade));
                    Line(tail,b,.041f*power*fade,tint);
                    Line(Vector3.Lerp(tail,b,.55f),b,.018f*power*power*fade,Color.white);
                    if (t < .4f) Star(a,.24f*power*(1-2.5f*t),tint);
                    Star(b,.34f*power*fade,tint);
                    Star(b,.18f*fade,Color.white);
                    continue;
                }
                Star(b,1.25f*(1-t)*(1-t),new Color(1,.6f,.08f,1-t));
                Star(b,.78f*(1-t)*(1-t),Color.white);
                Vector3 last = b + _right*t*1.6f;
                for (int j=1; j<=20 && t<.7f; j++)
                {
                    float angle = j*Mathf.PI*.1f;
                    Vector3 edge = b + (_up*Mathf.Sin(angle)+_right*Mathf.Cos(angle))*t*1.6f;
                    Line(last,edge,.042f*(1-t),new Color(1,.53f,.12f,.7f-t));
                    last = edge;
                }
                for (int j=0; j<12; j++)
                {
                    var axis = (_up*Mathf.Sin(j*2.4f)+_right*Mathf.Cos(j*2.4f))*(1+j%4*.32f);
                    Line(b+axis*t, b+axis*(t+.24f), .065f*(1-t), new Color(1,.28f+.17f*(j%4),.02f,1-t));
                }
            }
            int highestPromotion = 0;
            CollectFocus(em);
            SelectedCount = InspectedCount = FlashCount = Footprints = 0;
            foreach (var enemy in _selection.Inspection)
                _inspected[InspectedCount++] = SelectionRing(em.GetComponentData<LocalTransform>(enemy).Position,em.HasComponent<GunshipFlight>(enemy),em.HasComponent<TitanWalker>(enemy) ? _heavy.Radius+.27f : .68f);
            foreach (var unit in Units)
            {
                if (!em.HasComponent<Combatant>(unit))
                {
                    _flashUntil.Remove(unit);
                    continue;
                }
                var c = em.GetComponentData<Combatant>(unit);
                // Zero denotes deployment or Editor seeding. Consume once across camera renders.
                if (c.PromotedAt > 0 && c.PromotedAt > previous)
                    highestPromotion = Mathf.Max(highestPromotion, c.Rank);
                var pose = em.GetComponentData<LocalTransform>(unit);
                Vector3 core = pose.TransformPoint(c.CoreLocal);
                float depth = Vector3.Dot(core-camera.transform.position,_forward);
                if (depth <= 0) continue;
                if (c.Titan)
                {
                    var body=em.GetComponentData<TitanWalker>(unit);
                    bool charging=body.Charging!=Entity.Null;
                    _audio.Charge(charging,fireVolume);
                    if (charging)
                    {
                        Vector3 muzzle=pose.TransformPoint(c.MuzzleLocal);
                        float charge=Mathf.Clamp01((float)(now-body.Started)/_heavy.Charge);
                        float size=(.16f+.57f*charge)*_heavy.Glow*(1+c.Rank*.13f);
                        var ion=Color.Lerp(new Color(.05f,.65f,1),new Color(.8f,.28f,1),c.Rank/3f);
                        Star(muzzle,size,ion);
                        Star(muzzle,size*.51f,Color.white);
                        for(int j=0;j<3+c.Rank;j++)
                        {
                            float angle=(float)now*6.5f+2*Mathf.PI*j/(3+c.Rank);
                            var ray=_right*Mathf.Cos(angle)+_up*Mathf.Sin(angle);
                            Line(muzzle+ray*(1.1f-charge*.45f),muzzle+ray*size*.5f,.034f,ion);
                        }
                    }
                }
                if (c.Air)
                {
                    var projected = new Vector3(core.x,BasinSurface.Height(pose.Position.xz),core.z);
                    var team = c.Hostile ? HostileLine : FriendlyLine;
                    Ring(projected,.42f,new Color(.015f,.016f,.02f,.52f));
                    Line(projected+Vector3.up*.08f,core-Vector3.up*.38f,.016f,new Color(team.r,team.g,team.b,.45f));
                    Ring(core-Vector3.up*.36f,.79f,team,true);
                }
                else Ring(pose.Position, c.Titan ? _heavy.Radius : _movement.CollisionRadius, c.Hostile ? HostileLine : FriendlyLine);
                Footprints++;
                if (!c.Hostile && em.IsComponentEnabled<UnitSelected>(unit))
                    _selected[SelectedCount++] = SelectionRing(pose.Position,c.Air,c.Titan ? _heavy.Radius+.27f : .68f);
                if (c.Hostile && Marked(unit)) Brackets(core);
                if (_flashUntil.TryGetValue(unit, out double until))
                {
                    if (until > now) _shooters[FlashCount++] = em.GetComponentData<LocalToWorld>(unit).Value;
                    else _flashUntil.Remove(unit);
                }
                if (_hud.Pulse == unit)
                {
                    float remaining = Mathf.Clamp01((_hud.PulseUntil-Time.unscaledTime)/.55f);
                    Ring(pose.Position,.76f+.34f*(1-remaining),new Color(1,.82f,.27f,remaining));
                }
                float scale = Mathf.Clamp(depth/25f,.72f,1.55f);
                Vector3 p = core + _up*((c.Titan ? 1.35f : c.Melee || c.Air ? 1.08f : .65f)+.16f*scale);
                if (c.Rank > 0)
                {
                    float age = (float)(now - c.PromotedAt);
                    if (c.PromotedAt > 0 && age < .85f)
                    {
                        float fade = 1-age/.85f;
                        Ring(pose.Position,.72f+(1-fade)*(.55f+.14f*c.Rank),new Color(1,.71f,.08f,fade));
                        Star(core+_up*(1-fade),.56f*fade,new Color(1,.82f,.25f,fade));
                    }
                    for (int j=0; j<c.Rank; j++)
                        RankStar(p+(_up*.265f+_right*((j-(c.Rank-1)*.5f)*.32f))*scale,.15f*scale);
                }
                Line(p-_right*(.57f*scale),p+_right*(.57f*scale),.083f*scale,new Color(.01f,.012f,.02f,.9f));
                var left = p-_right*(.53f*scale);
                Line(left,left+_right*(1.06f*scale*c.Health/c.Maximum),.047f*scale,
                    c.Hostile ? new Color(1,.04f,.01f) : new Color(.16f,1,.24f));
            }
            if (highestPromotion > 0) _audio.Promote(highestPromotion,now,promotionVolume);
            _mesh.Clear();
            _mesh.SetVertices(_vertices);
            _mesh.SetColors(_colors);
            _mesh.SetTriangles(_indices,0);
        }

        // One marker per distinct live order among the currently selected friendlies.
        internal void CollectFocus(EntityManager em)
        {
            _focused.Clear();
            foreach (var e in Units)
            {
                if (!em.HasComponent<UnitSelected>(e) || !em.IsComponentEnabled<UnitSelected>(e)) continue;
                var order = em.GetComponentData<Combatant>(e);
                if (order.Automatic) continue;
                var target = order.Focus;
                if (target != Entity.Null && em.HasComponent<Combatant>(target)) _focused.Add(target);
            }
        }

        internal bool Marked(Entity e) => _focused.Contains(e);

        private void Brackets(Vector3 core)
        {
            var gold = new Color(1,.69f,.045f);
            for (int i=0; i<4; i++)
            {
                Vector3 x = (i%2==0 ? _right : -_right);
                Vector3 y = (i<2 ? _up : -_up);
                Vector3 tip = core+x*.73f+y*.57f;
                Line(tip,tip-x*.27f,.04f,gold);
                Line(tip,tip-y*.23f,.04f,gold);
            }
        }

        private static Matrix4x4 SelectionRing(Vector3 p,bool air,float size) =>
            air ? Matrix4x4.TRS(p-Vector3.up*.305f,Quaternion.identity,Vector3.one*1.22f) :
            Matrix4x4.TRS(p + Vector3.up*.055f, BasinSurface.Tilt(p), Vector3.one*size);

        private void Ring(Vector3 center, float radius, Color tint, bool air=false)
        {
            int start = _vertices.Count;
            center.y += .055f;
            var slope = air ? Quaternion.identity : BasinSurface.Tilt(center);
            for (int i=0; i<Circle.Length; i++)
            {
                Vector3 axis = slope*Circle[i];
                _vertices.Add(center+axis*(radius-.031f));
                _vertices.Add(center+axis*(radius+.031f));
                _colors.Add(tint);
                _colors.Add(tint);
                int a=start+i*2, b=start+(i+1)%Circle.Length*2;
                _indices.Add(a); _indices.Add(b); _indices.Add(b+1);
                _indices.Add(a); _indices.Add(b+1); _indices.Add(a+1);
            }
        }

        private void RankStar(Vector3 p, float radius)
        {
            int start = _vertices.Count;
            for (int j=0; j<10; j++)
            {
                float angle = j*Mathf.PI*.2f;
                _vertices.Add(p+(_up*Mathf.Cos(angle)+_right*Mathf.Sin(angle))*(j%2==0 ? radius : radius*.45f));
                _colors.Add(new Color(1,.71f,.08f));
                _indices.Add(start+10);
                _indices.Add(start+j);
                _indices.Add(start+(j+1)%10);
            }
            _vertices.Add(p);
            _colors.Add(Color.white);
        }

        private void Star(Vector3 p, float radius, Color tint)
        {
            Line(p-_right*radius,p+_right*radius,radius*.22f,tint);
            Line(p-_up*radius,p+_up*radius,radius*.22f,tint);
        }

        private void Line(Vector3 a, Vector3 b, float size, Color tint)
        {
            int n = _vertices.Count;
            var offset = Vector3.Cross(_forward,b-a).normalized*size;
            _vertices.Add(a-offset); _vertices.Add(a+offset);
            _vertices.Add(b+offset); _vertices.Add(b-offset);
            for (int i=0;i<4;i++) _colors.Add(tint);
            _indices.Add(n); _indices.Add(n+1); _indices.Add(n+2);
            _indices.Add(n); _indices.Add(n+2); _indices.Add(n+3);
        }

        internal void Draw(RasterCommandBuffer cmd, Mesh ring)
        {
            // Redraw only the illuminated slot of current shooters. The shared ECS materials stay intact.
            if (FlashCount > 0)
                cmd.DrawMeshInstanced(_stage.drone, SignalSubmesh, _stage.visibility, 4, _shooters, FlashCount);
            if (ring && SelectedCount > 0)
                cmd.DrawMeshInstanced(ring, 0, _friendlyRing, 3, _selected, SelectedCount);
            if (ring && InspectedCount > 0)
                cmd.DrawMeshInstanced(ring, 0, _hostileRing, 3, _inspected, InspectedCount);
            if (_indices.Count > 0) cmd.DrawMesh(_mesh,Matrix4x4.identity,pulse,0,0);
        }
    }
}
