using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    internal struct GunshipFlight : IComponentData
    {
        internal const float Radius = 1.2f;
        internal float2 Goal, Offset;
        internal float Speed;
        internal bool Moving, Blocked;
    }

    internal partial class DroneCombatSystem
    {
        private EntityQuery _aircraft;
        private Bounds[] _airCover = System.Array.Empty<Bounds>();

        internal void CacheAirCover()
        {
            _airCover = new Bounds[Cover.Length];
            for (int i=0;i<Cover.Length;i++)
            {
                var b = Cover[i].bounds;
                b.Expand(new Vector3(2*GunshipFlight.Radius,0,2*GunshipFlight.Radius));
                _airCover[i] = b;
            }
        }

        // The two wing positions are assigned left-to-right, independent of ground slots.
        internal void OrderAircraft(Entity unit, Entity focus, float2 click, float offset)
        {
            var em = EntityManager;
            if (em.GetComponentData<Combatant>(unit).Hostile) return;
            if (focus!=Entity.Null && (!em.HasComponent<Combatant>(focus) ||
                !em.GetComponentData<Combatant>(focus).Hostile || em.HasComponent<GunshipFlight>(focus))) return;
            SetOrder(unit,focus);
            var flight = em.GetComponentData<GunshipFlight>(unit);
            flight.Goal = click;
            flight.Offset = new float2(offset,0);
            flight.Moving = true;
            flight.Blocked = false;
            em.SetComponentData(unit,flight);
        }

        private float FloorAt(float2 point, AirStats settings)
        {
            float floor = BasinSurface.Height(point) + settings.Margin;
            const float r = GunshipFlight.Radius;
            for (int i=0;i<4;i++)
            {
                var edge = point+new float2((i&1)==0 ? r : -r,(i&2)==0 ? r : -r);
                floor = math.max(floor,BasinSurface.Height(edge)+settings.Margin);
            }
            foreach (var bounds in _airCover)
            {
                var min = bounds.min;
                var max = bounds.max;
                if (point.x>=min.x && point.x<=max.x && point.y>=min.z && point.y<=max.z)
                    floor = math.max(floor,max.y+settings.Margin);
            }
            return floor;
        }

        private void FlyWing(NativeArray<Entity> wing, AirStats settings, double now, float dt)
        {
            var em = EntityManager;
            dt = math.min(dt,.05f);
            foreach (var e in wing)
            {
                var f = em.GetComponentData<GunshipFlight>(e);
                var c = em.GetComponentData<Combatant>(e);
                var pose = em.GetComponentData<LocalTransform>(e);
                var p = pose.Position;
                bool focus = em.HasComponent<Combatant>(c.Focus);
                if (focus && !f.Blocked)
                {
                    f.Goal = em.GetComponentData<LocalTransform>(c.Focus).Position.xz;
                    f.Moving = c.Target!=c.Focus && now<c.ApproachUntil;
                }
                var delta = f.Goal+f.Offset-p.xz;
                float distance = math.length(delta);
                if (distance<=settings.Tolerance || f.Blocked) f.Moving = false;
                var direction = math.normalizesafe(delta);
                float desired = math.min(settings.Speed,math.sqrt(2*settings.Acceleration*distance));
                f.Speed = f.Moving ? Mathf.MoveTowards(f.Speed,desired,settings.Acceleration*dt) : 0;
                float2 next = p.xz + direction*math.min(distance,f.Speed*dt);
                // Separate only the small air wing. Never feed airborne bodies to ground avoidance.
                foreach (var other in wing)
                {
                    if (other==e || !f.Moving) continue;
                    var center = em.GetComponentData<LocalTransform>(other).Position.xz;
                    const float diameter = 2*GunshipFlight.Radius;
                    if (math.distancesq(next,center)>=diameter*diameter) continue;
                    var away = math.normalizesafe(p.xz-center);
                    var tangent = new float2(-away.y,away.x);
                    if (math.dot(tangent,direction)<-.01f) tangent = -tangent;
                    next = p.xz+tangent*f.Speed*dt;
                    if (math.distance(center,f.Goal+f.Offset)<diameter &&
                        !em.GetComponentData<GunshipFlight>(other).Moving)
                    {
                        next = p.xz;
                        f.Blocked = true;
                    }
                }

                float floor = FloorAt(next,settings);
                float look = f.Moving ? math.min(distance,settings.Speed*.75f) : 0;
                float desiredY = math.max(BasinSurface.Height(p.xz)+settings.Clearance,FloorAt(p.xz,settings));
                desiredY = math.max(desiredY,math.max(floor,FloorAt(p.xz+direction*look,settings)));
                p.y = Mathf.MoveTowards(p.y,math.min(settings.Ceiling,desiredY),settings.Climb*dt);
                // At a steep edge, climb before crossing rather than snapping to the far surface.
                if (floor>settings.Ceiling) f.Blocked = true;
                if (f.Blocked || p.y<floor)
                {
                    next = p.xz;
                    f.Speed = 0;
                    if (f.Blocked) f.Moving = false;
                }
                var face = next-p.xz;
                if (!f.Moving && em.HasComponent<Combatant>(c.Target))
                    face = em.GetComponentData<LocalTransform>(c.Target).Position.xz-p.xz;
                if (math.lengthsq(face)>1e-7f)
                {
                    float3 forward = math.forward(pose.Rotation);
                    float yaw = math.atan2(forward.x,forward.z);
                    float turn = math.atan2(face.x,face.y)-yaw;
                    float limit = settings.Turn*dt;
                    pose.Rotation = quaternion.RotateY(yaw+math.clamp(math.atan2(math.sin(turn),math.cos(turn)),-limit,limit));
                }
                p.xz = next;
                pose.Position = p;
                em.SetComponentData(e,pose);
                em.SetComponentData(e,f);
            }
        }
    }
}
