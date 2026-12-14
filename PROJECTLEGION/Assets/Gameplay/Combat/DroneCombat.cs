using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    [System.Serializable]
    public struct RankStep
    {
        [Min(0), InspectorName("Required Kills"), Tooltip("Cumulative kills. Thresholds must increase with rank.")]
        public int kills;
        [Min(1), InspectorName("Maximum HP")] public int hp;
        [Min(1), InspectorName("Attack Damage")] public int damage;
        [Min(.1f), InspectorName("Attack Interval (s)")] public float interval;
    }

    internal struct DroneRanks : IComponentData
    {
        public RankStep Recruit, Veteran, Elite, Ace;
        public float Range, SearchInterval;

        internal byte For(int kills) => (byte)(kills >= Ace.kills ? 3 : kills >= Elite.kills ? 2 :
            kills >= Veteran.kills ? 1 : 0);

        internal RankStep Stats(byte rank) => rank switch
        {
            3 => Ace, 2 => Elite, 1 => Veteran, _ => Recruit
        };

        internal void Apply(ref Combatant unit, int kills, double now)
        {
            unit.Kills = kills;
            byte rank = For(kills);
            if (rank == unit.Rank) return;
            var stats = Stats(rank);
            // Preserve missing HP and the deadline for the shot already on cooldown.
            if (unit.Health > 0)
                unit.Health = math.clamp(unit.Health + stats.hp - unit.Maximum, 1, stats.hp);
            unit.Maximum = stats.hp;
            unit.Damage = stats.damage;
            unit.Interval = stats.interval;
            unit.Rank = rank;
            unit.PromotedAt = now;
        }
    }

    internal struct AssaultRanks : IComponentData
    {
        public DroneRanks Table;
    }

    internal struct Combatant : IComponentData
    {
        public bool Hostile;
        public byte Rank;
        public int Kills;
        public double PromotedAt;
        public int Health, Maximum, Damage;
        public float Range, Interval, SearchInterval;
        public float3 MuzzleLocal, CoreLocal;
        public double NextShot, NextSearch, ShowUntil;
        public Entity Target, Focus;
        public double ApproachUntil, ProgressAt;
        public float2 ProgressPoint;
        public bool FocusBlocked, Melee, Automatic, Tank, Air, Titan;
        public byte BurstIndex;
        public byte Attempts;
        public double RetryAt;
    }

    internal struct PulseEvent : IBufferElementData, System.IComparable<PulseEvent>
    {
        public ulong ShooterId;
        public byte Rank;
        public MissilePhase Phase;
        public uint LaunchId;
        public ulong VictimId;
        public float Radius;

        public int CompareTo(PulseEvent other)
        {
            int order = ShooterId.CompareTo(other.ShooterId);
            if (order==0) order = LaunchId.CompareTo(other.LaunchId);
            return order!=0 ? order : VictimId.CompareTo(other.VictimId);
        }
        public Entity Source, Target;
        public float3 From, To;
        public float CenterDistance;
        public bool Hostile, Destroyed, Melee, Air, Titan;
        public int Damage;
    }

    internal static class DronePaint
    {
        internal static void HideBeacon(EntityManager em, Entity root)
        {
            if (em.HasBuffer<LinkedEntityGroup>(root))
            {
                using var group = em.GetBuffer<LinkedEntityGroup>(root).ToNativeArray(Allocator.Temp);
                foreach (var item in group) Hide(item.Value);
            }
            else Hide(root);

            void Hide(Entity part)
            {
                if (em.HasComponent<MaterialMeshInfo>(part))
                    em.SetComponentEnabled<MaterialMeshInfo>(part,false);
            }
        }

        // Preserve baked multi-material ranges and mesh indices. Clone only the reference table.
        internal static void Apply(EntityManager em, Entity root, Material hull, Material signal)
        {
            if (!em.HasBuffer<LinkedEntityGroup>(root)) { Paint(root); return; }
            using var group = em.GetBuffer<LinkedEntityGroup>(root).ToNativeArray(Allocator.Temp);
            foreach (var member in group) Paint(member.Value);

            void Paint(Entity part)
            {
                if (!em.HasComponent<RenderMeshArray>(part)) return;
                var array = em.GetSharedComponentManaged<RenderMeshArray>(part);
                var refs = (UnityObjectRef<Material>[])array.MaterialReferences.Clone();
                for (int i = 0; i < refs.Length; i++)
                    refs[i] = refs[i].Value.name == "Signals" ? signal : hull;
                em.SetSharedComponentManaged(part, new RenderMeshArray(refs, array.MeshReferences, array.MaterialMeshIndices));
            }
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(BasinProjectionSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    internal partial class DroneCombatSystem : SystemBase
    {
        private EntityQuery _units;
        internal BoxCollider[] Cover = System.Array.Empty<BoxCollider>();

        // Combat uses the basin's physical surface, not inflated navigation footprints.
        internal bool Clear(float3 from, float3 to) => ClearSegment(from,to,out _);

        private bool ClearSegment(float3 from, float3 to, out float3 end)
        {
            end = to;
            float length = math.distance(from, to);
            if (length < .0001f) return true;
            var ray = new Ray(from, (to - from) / length);
            var basin = BasinSurface.Active;
            bool blocked = false;
            if (basin && basin.Ground && basin.Ground.Raycast(ray, out var terrain, length))
            {
                length = terrain.distance;
                end = terrain.point;
                blocked = true;
            }
            foreach (var box in Cover)
            {
                if (!box || !box.enabled || !box.gameObject.activeInHierarchy) continue;
                // Physics rays alone miss a source already inside a collider.
                if (box.bounds.Contains(from) && box.ClosestPoint(from) == (Vector3)from)
                {
                    end = from;
                    return false;
                }
                if (!box.Raycast(ray, out var hit, length)) continue;
                length = hit.distance;
                end = hit.point;
                blocked = true;
            }
            return !blocked;
        }

        internal bool Visible(LocalTransform pose, Combatant state, Entity target, out float3 from, out float3 to)
        {
            var other = EntityManager.GetComponentData<LocalTransform>(target);
            if (state.Melee && math.distance(pose.Position,other.Position) <= state.Range &&
                !ContactClear(pose.Position.xz, other.Position.xz))
            {
                from = to = default;
                return false;
            }
            return SightLine(pose, state, other.TransformPoint(EntityManager.GetComponentData<Combatant>(target).CoreLocal),
                out from, out to);
        }

        internal bool SightLine(LocalTransform pose, Combatant state, float3 core, out float3 from, out float3 to)
        {
            from = pose.TransformPoint(state.MuzzleLocal);
            if (state.Tank)
                from = pose.Position + (float3)(BasinSurface.Tilt(pose.Position)*(Vector3)(from-pose.Position));
            to = core;
            return Clear(pose.TransformPoint(state.CoreLocal), from) && Clear(from, to);
        }
        private void Halt(Entity unit)
        {
            if (EntityManager.HasComponent<TitanWalker>(unit))
            {
                var body=EntityManager.GetComponentData<TitanWalker>(unit);
                body.Moving=false;
                body.Speed=0;
                body.Charging=Entity.Null;
                EntityManager.SetComponentData(unit,body);
            }
            // Navigation releases pending requests and route ownership on a disabled target.
            if (EntityManager.HasComponent<GunshipFlight>(unit))
            {
                var flight = EntityManager.GetComponentData<GunshipFlight>(unit);
                flight.Moving = false;
                flight.Speed = 0;
                EntityManager.SetComponentData(unit,flight);
            }
            EntityManager.SetComponentEnabled<UnitMoveTarget>(unit, false);
            EntityManager.SetComponentData(unit, default(UnitArrivalState));
        }

        internal bool SetOrder(Entity unit, Entity focus)
        {
            var em = EntityManager;
            if (!em.HasComponent<Combatant>(unit)) return false;
            var state = em.GetComponentData<Combatant>(unit);
            if (state.Hostile) return false;
            bool move = true;
            state.FocusBlocked = false;
            if (state.Focus != Entity.Null || focus != Entity.Null)
            {
                state.Target = Entity.Null;
                state.NextSearch = 0;
            }
            state.Focus = focus;
            state.Automatic = false;
            state.Attempts = 0;
            state.RetryAt = 0;
            if (focus != Entity.Null)
            {
                if (!em.HasComponent<Combatant>(focus) || !em.GetComponentData<Combatant>(focus).Hostile ||
                    ((state.Melee || state.Air) && em.HasComponent<GunshipFlight>(focus)))
                    return false;
                var pose = em.GetComponentData<LocalTransform>(unit);
                move = !Valid(focus,state,pose.Position) || !Visible(pose,state,focus,out _,out _);
                // A melee focus reserves a contact slot instead of joining the ranged formation.
                if (state.Melee) move = false;
                if (!move) Halt(unit);
                state.ProgressPoint = pose.Position.xz;
                state.ProgressAt = World.Time.ElapsedTime;
                state.ApproachUntil = state.ProgressAt + 30;
            }
            em.SetComponentData(unit,state);
            return move;
        }

        private void ReleaseFocus(Entity unit, ref Combatant state, bool blocked)
        {
            Halt(unit);
            state.Focus = state.Target = Entity.Null;
            state.FocusBlocked = blocked;
            state.Automatic = false;
            state.NextSearch = 0;
        }

        private void BlockApproach(Entity unit, ref Combatant state)
        {
            if (state.Automatic)
            {
                ReleaseFocus(unit, ref state, true);
                return;
            }
            Halt(unit);
            state.FocusBlocked = true;
        }

        // Sample only at the configured target-search cadence. A normal detour
        // counts as progress even when it initially moves away from the enemy.
        private void CheckProgress(Entity unit, ref Combatant state, float2 position, double now)
        {
            if (state.Automatic || !EntityManager.IsComponentEnabled<UnitMoveTarget>(unit)) return;
            if (math.distancesq(state.ProgressPoint,position) >= .5f*.5f)
            {
                state.ProgressAt = now;
                state.ProgressPoint = position;
                state.ApproachUntil = now + 30;
                return;
            }
            double stalled = now - state.ProgressAt;
            if (stalled < 4) return;
            var nav = EntityManager.GetComponentData<UnitNavigationState>(unit);
            var detector = World.GetExistingSystemManaged<UnitStuckDetectionSystem>();
            bool waiting = detector != null &&
                StuckProbe.IsWaiting(EntityManager.GetComponentData<UnitMovementProgress>(unit),detector.Epoch);
            // Let pending recovery finish while the unit defends itself in place.
            if (waiting || nav.Recovery.Phase == NavigationRecoveryPhase.Cooldown || stalled >= 8)
                state.FocusBlocked = true;
        }

        // A clear chest-height ray alone could cross a short impassable ledge.
        private bool ContactClear(float2 from, float2 to)
        {
            var nav = World.GetExistingSystemManaged<UnitNavigationSystem>();
            if (nav == null || !nav.GridReady) return false;
            var grid = nav.RecoveryGrid;
            int steps = math.max(1, (int)math.ceil(math.distance(from,to) / grid.CellSize));
            var previous = from;
            for (int i = 1; i <= steps; i++)
            {
                var point = math.lerp(from,to,(float)i/steps);
                if (!grid.TryWorldToCell(previous,out var a) || !grid.TryWorldToCell(point,out var b) ||
                    !NavigationMovementConstraint.Create(grid,a,b).Allows(previous,point)) return false;
                previous = point;
            }
            return true;
        }

        private ulong _contactCommand = 1UL << 63;

        private void Approach(Entity unit, ref Combatant state, float3 origin, double now,
            SpatialGrid occupancy, NativeArray<Entity> units)
        {
            var em = EntityManager;
            var target = em.GetComponentData<LocalTransform>(state.Focus).Position;
            var nav = World.GetExistingSystemManaged<UnitNavigationSystem>();
            bool moving = em.IsComponentEnabled<UnitMoveTarget>(unit);
            if (now >= state.ApproachUntil || nav == null || !nav.GridReady)
            {
                BlockApproach(unit, ref state);
                return;
            }
            if (now < state.RetryAt) return;
            var old = em.GetComponentData<UnitNavigationState>(unit);
            if (moving && !old.Failed &&
                math.distance(em.GetComponentData<UnitMoveTarget>(unit).DestinationXZ,target.xz) < state.Range)
                return;
            if (state.Attempts >= 5)
            {
                BlockApproach(unit, ref state);
                return;
            }
            state.RetryAt = now + .8;
            var grid = nav.RecoveryGrid;
            float diameter = World.GetExistingSystemManaged<UnitMovementSystem>().CollisionRadius * 2;
            float radius = math.max(diameter+.03f, state.Range-.32f);
            float2 outward = math.normalizesafe(origin.xz-target.xz, new float2(0,-1));
            int attempt = state.Attempts++;
            for (int i = 0; i < 16; i++)
            {
                // Fan out from the near side, alternating left/right. Rotate failed retries.
                int offset = (i+1)/2 * (i%2 == 0 ? 1 : -1) + attempt;
                var slot = target.xz + math.mul(float2x2.Rotate(offset * math.PI/8), outward) * radius;
                if (!grid.TryWorldToCell(slot,out var cell) || !grid.TryGetNode(cell,out var node) ||
                    !node.Walkable || !occupancy.IsUnitPositionClear(unit,slot,diameter) ||
                    !ContactClear(slot,target.xz)) continue;
                bool taken = false;
                foreach (var other in units)
                    // Ranged focus slots are transit goals. Drones halt at weapon range.
                    if (other != unit && em.IsComponentEnabled<UnitMoveTarget>(other) &&
                        em.GetComponentData<Combatant>(other).Melee &&
                        math.distance(em.GetComponentData<UnitMoveTarget>(other).DestinationXZ,slot) < diameter+.04f)
                    {
                        taken = true;
                        break;
                    }
                if (taken) continue;
                var goal = new float3(slot.x,BasinSurface.Height(slot),slot.y);
                if (math.distance(goal,target) > state.Range) continue;
                em.SetComponentData(unit, new UnitMoveTarget { DestinationXZ = slot });
                em.SetComponentEnabled<UnitMoveTarget>(unit,true);
                em.SetComponentData(unit, new UnitNavigationState
                {
                    Command = ++_contactCommand, CommandClick = goal, PreferredSlot = slot,
                    FormationForward = -outward, FormationCount = 1, FormationSpacing = diameter,
                    HasHeightHint = true, ModeVersion = nav.ModeVersion, TargetVersion = old.TargetVersion
                });
                em.SetComponentData(unit,new UnitArrivalState
                {
                    OriginalSlot = slot, FormationForward = -outward, Spacing = diameter,
                    CommandVersion = em.GetComponentData<UnitArrivalState>(unit).CommandVersion + 1
                });
                em.SetComponentData(unit,UnitArrivalSystem.ResetProgress(em.GetComponentData<UnitMovementProgress>(unit)));
                return;
            }
            Halt(unit);
        }

        protected override void OnCreate()
        {
            RequireForUpdate<PulseEvent>();
            _aircraft = GetEntityQuery(typeof(GunshipFlight), typeof(Combatant));
            _units = GetEntityQuery(typeof(Combatant), typeof(LocalTransform), typeof(UnitId));
        }

        protected override void OnUpdate()
        {
            var em = EntityManager;
            var stream = SystemAPI.GetSingletonEntity<DroneRanks>();
            var events = SystemAPI.GetSingletonBuffer<PulseEvent>();
            events.Clear();
            bool mission=em.HasComponent<MissionProgress>(stream);
            var match=mission ? em.GetComponentData<MissionProgress>(stream) : default;
            if (mission && match.Phase!=MissionPhase.Active) return;

            Simulate(stream,events);
            if (!mission) return;
            match.Resolve(em,stream,SystemAPI.Time.ElapsedTime);
            em.SetComponentData(stream,match);
            if (match.Phase==MissionPhase.Active) return;

            World.GetExistingSystemManaged<UnitMoveCommandSystem>()?.CancelPending();
            if (em.HasBuffer<MissileFlight>(stream)) em.GetBuffer<MissileFlight>(stream).Clear();
            foreach (var member in em.GetBuffer<MissionMember>(stream,true))
            {
                if (!em.HasComponent<Combatant>(member.Unit)) continue;
                var state=em.GetComponentData<Combatant>(member.Unit);
                ReleaseFocus(member.Unit,ref state,false);
                em.SetComponentData(member.Unit,state);
            }
        }

        private void Simulate(Entity stream, DynamicBuffer<PulseEvent> events)
        {
            var em=EntityManager;
            double now = SystemAPI.Time.ElapsedTime;
            var snapshot = World.GetExistingSystemManaged<UnitSpatialGridSystem>().GetSnapshot();
            using var units = _units.ToEntityArray(Allocator.Temp);
            using var wing = _aircraft.IsEmptyIgnoreFilter ? default(NativeArray<Entity>) : _aircraft.ToEntityArray(Allocator.Temp);
            var heavy = em.HasComponent<TitanStats>(stream) ? em.GetComponentData<TitanStats>(stream) : default;
            var air = em.HasComponent<AirStats>(stream) ? em.GetComponentData<AirStats>(stream) : default;
            if (wing.Length>0) FlyWing(wing,air,now,SystemAPI.Time.DeltaTime);
            DynamicBuffer<MissileFlight> flights = default;
            TankStats tank = default;
            if (em.HasBuffer<MissileFlight>(stream))
            {
                flights = em.GetBuffer<MissileFlight>(stream);
                tank = em.GetComponentData<TankStats>(stream);
                Fly(flights, events, units, SystemAPI.Time.DeltaTime);
            }
            bool ready = false;
            foreach (var unit in units)
            {
                var state = em.GetComponentData<Combatant>(unit);
                if (state.Titan) Walk(unit,heavy,units,SystemAPI.Time.DeltaTime);
                var pose = em.GetComponentData<LocalTransform>(unit);
                var origin = pose.Position;
                if (state.Target != Entity.Null && !Valid(state.Target, state, origin))
                    state.Target = Entity.Null;
                bool searchDue = now >= state.NextSearch;
                if (state.Focus != Entity.Null)
                {
                    var focus = state.Focus;
                    if (!em.HasComponent<Combatant>(focus) || em.GetComponentData<Combatant>(focus).Hostile == state.Hostile)
                        ReleaseFocus(unit,ref state,false);
                    else if (state.Target != focus && (searchDue || (state.Target != Entity.Null && now >= state.NextShot)))
                    {
                        // A pending fallback hit must yield to a clear commanded shot.
                        state.NextSearch = now + state.SearchInterval;
                        if (Valid(focus,state,origin) && Visible(pose,state,focus,out _,out _))
                        {
                            Halt(unit);
                            state.Target = focus;
                            state.FocusBlocked = false;
                            state.ProgressPoint = origin.xz;
                            state.ProgressAt = now;
                        }
                        else
                        {
                            if (state.Target != Entity.Null && !Visible(pose,state,state.Target,out _,out _))
                                state.Target = Entity.Null;
                            CheckProgress(unit,ref state,origin.xz,now);
                            if (state.FocusBlocked)
                            {
                                if (em.IsComponentEnabled<UnitMoveTarget>(unit) && now >= state.ApproachUntil)
                                    Halt(unit);
                            }
                            else if (state.Titan)
                            {
                                if (!em.GetComponentData<TitanWalker>(unit).Moving)
                                    BlockApproach(unit,ref state);
                            }
                            else if (state.Air)
                            {
                                var flight = em.GetComponentData<GunshipFlight>(unit);
                                if (!flight.Moving || flight.Blocked || now>=state.ApproachUntil)
                                    BlockApproach(unit,ref state);
                            }
                            else if (state.Melee)
                            {
                                if (!ready) { snapshot.Build.Complete(); ready = true; }
                                Approach(unit, ref state, origin, now, snapshot.Grid, units);
                            }
                            else if (!em.IsComponentEnabled<UnitMoveTarget>(unit) ||
                                     em.GetComponentData<UnitNavigationState>(unit).Failed)
                                BlockApproach(unit,ref state);
                        }
                    }
                }
                bool fallback = state.Focus != Entity.Null && state.FocusBlocked;
                bool acquire = fallback ? searchDue : state.Focus == Entity.Null && now >= state.NextSearch;
                if (state.Target == Entity.Null && acquire)
                {
                    state.NextSearch = now + state.SearchInterval;
                    if (!ready) { snapshot.Build.Complete(); ready = true; }
                    // Grid precedes movement. Pad broad phase, then check current 3D range.
                    float best = float.MaxValue;
                    ulong id = ulong.MaxValue;
                    // Never interrupt a player ground move to pursue a nearby enemy.
                    float search = state.Melee && !state.FocusBlocked && !em.IsComponentEnabled<UnitMoveTarget>(unit)
                        ? math.max(6f, state.Range) : state.Range;
                    if (snapshot.Grid.TryQuery(origin.xz, search + 1, unit, out var neighbors))
                        while (neighbors.MoveNext(out var entry)) Consider(entry.Entity);
                    // Only ranged ground units can target the separate airborne layer.
                    if (!state.Melee && !state.Air)
                        for (int i=0; i<wing.Length; i++) Consider(wing[i]);

                    void Consider(Entity e)
                    {
                        if (!em.HasComponent<Combatant>(e) || em.GetComponentData<Combatant>(e).Hostile == state.Hostile) return;
                        float d = math.distancesq(origin, em.GetComponentData<LocalTransform>(e).Position);
                        ulong candidate = em.GetComponentData<UnitId>(e).Value;
                        if (d > search * search || d > best || (d == best && candidate >= id)) return;
                        if (!Visible(pose, state, e, out _, out _)) return;
                        if (!fallback) state.FocusBlocked = false;
                        best = d;
                        id = candidate;
                        state.Target = e;
                    }
                    if (state.Target != Entity.Null && best > state.Range * state.Range)
                    {
                        state.Focus = state.Target;
                        state.Target = Entity.Null;
                        state.Automatic = true;
                        state.Attempts = 0;
                        state.RetryAt = 0;
                        state.ApproachUntil = now + 12;
                    }
                }
                // Movement owns travel turns. Keep the last combat yaw in ECS
                // between strikes and after death/cancellation of the target.
                if (state.Melee && state.Target != Entity.Null &&
                    (!em.IsComponentEnabled<UnitMoveTarget>(unit) || state.FocusBlocked || now >= state.NextShot))
                {
                    float2 aim = em.GetComponentData<LocalTransform>(state.Target).Position.xz - origin.xz;
                    if (math.lengthsq(aim) > .0001f)
                    {
                        pose.Rotation = quaternion.RotateY(math.atan2(aim.x,aim.y));
                        em.SetComponentData(unit,pose);
                    }
                }
                // Stable first-contact delay breaks up synchronized fire across a row.
                if (state.Target != Entity.Null && state.NextShot == 0)
                    state.NextShot = now + (em.GetComponentData<UnitId>(unit).Value * 7 % 19) * state.Interval / 24;
                bool readyToFire = !state.Titan || CannonReady(unit,ref pose,ref state,heavy,now,SystemAPI.Time.DeltaTime);
                if (readyToFire && state.Target != Entity.Null && now >= state.NextShot)
                {
                    // Validate again on the actual damage tick, including a retained target.
                    if (Visible(pose, state, state.Target, out var from, out var to))
                    {
                        var shot = new PulseEvent { Source = unit, Target = state.Target, From = from, To = to,
                            CenterDistance = math.distance(origin, em.GetComponentData<LocalTransform>(state.Target).Position),
                            ShooterId = em.GetComponentData<UnitId>(unit).Value, Rank = state.Rank,
                            Hostile = state.Hostile, Melee = state.Melee, Air = state.Air, Titan = state.Titan, Damage = state.Damage };
                        if (state.Tank) Launch(ref shot,tank,flights);
                        events.Add(shot);
                        // Each round is a real hit. The interval runs from the first round.
                        if (state.Air && ++state.BurstIndex < 3)
                            state.NextShot = now + air.RoundSpacing;
                        else
                        {
                            state.NextShot = now + math.max(.05f,state.Interval -
                                (state.Air ? 2*air.RoundSpacing : 0));
                            state.BurstIndex = 0;
                        }
                    }
                    else
                    {
                        state.Target = Entity.Null;
                        state.NextSearch = now;
                    }
                }
                em.SetComponentData(unit, state);
            }

            // Simultaneous volley. Defer structural changes until all buffer reads finish.
            using var deaths = new NativeList<Entity>(Allocator.Temp);
            int shots = events.Length;
            // Stable shooter, launch and victim IDs order simultaneous impacts.
            if (shots > 1) events.AsNativeArray().Sort();
            for (int i = 0; i < shots; i++)
            {
                var hit = events[i];
                if (hit.Phase is MissilePhase.Launch or MissilePhase.Burst) continue;
                var victim = em.GetComponentData<Combatant>(hit.Target);
                if (victim.Health == 0 || victim.Hostile == hit.Hostile) continue;
                victim.Health = math.max(0, victim.Health - hit.Damage);
                victim.ShowUntil = now + 2;
                em.SetComponentData(hit.Target, victim);
                if (victim.Health != 0) continue;
                deaths.Add(hit.Target);
                hit.Destroyed = true;
                events.Add(hit);
            }
            if (deaths.Length == 0) return;
            var ranks = SystemAPI.GetSingleton<DroneRanks>();
            // Only the first lethal transition appends a death. A mutual kill earns credit
            // before cleanup, but a dead shooter cannot gain HP or return to play.
            for (int i = shots; i < events.Length; i++)
            {
                var killer = events[i].Source;
                // A projectile may outlive its owner. Keep attribution on the death
                // event, but never apply a promotion to a destroyed or recycled entity.
                if (!em.HasComponent<Combatant>(killer)) continue;
                var state = em.GetComponentData<Combatant>(killer);
                var table = state.Titan ? heavy.Ranks : state.Air ? air.Ranks : state.Tank ? tank.Ranks : state.Melee ? SystemAPI.GetSingleton<AssaultRanks>().Table : ranks;
                table.Apply(ref state, state.Kills + 1, now);
                em.SetComponentData(killer, state);
            }
            foreach (var dead in deaths) em.DestroyEntity(dead);
            foreach (var unit in units)
            {
                if (!em.HasComponent<Combatant>(unit)) continue;
                var state = em.GetComponentData<Combatant>(unit);
                if (state.Focus != Entity.Null && !em.HasComponent<Combatant>(state.Focus))
                    ReleaseFocus(unit, ref state, false);
                else if (state.Target != Entity.Null && !em.HasComponent<Combatant>(state.Target))
                    state.Target = Entity.Null;
                else continue;
                if (state.Titan && state.Target==Entity.Null)
                {
                    var walker=em.GetComponentData<TitanWalker>(unit);
                    walker.Charging=Entity.Null;
                    em.SetComponentData(unit,walker);
                }
                em.SetComponentData(unit, state);
            }
        }

        private bool Valid(Entity e, Combatant self, float3 origin) =>
            EntityManager.HasComponent<Combatant>(e) &&
            EntityManager.GetComponentData<Combatant>(e).Hostile != self.Hostile &&
            (!(self.Melee || self.Air) || !EntityManager.HasComponent<GunshipFlight>(e)) &&
            math.distancesq(origin, EntityManager.GetComponentData<LocalTransform>(e).Position) <= self.Range * self.Range;
    }
}
