using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    internal enum MissilePhase : byte { None, Launch, Burst, Splash }

    // Stored on the encounter stream. No structural changes per launch or impact.
    internal struct MissileFlight : IBufferElementData
    {
        internal PulseEvent Shot;
        internal float3 Position, Forward, LastPoint;
        internal float Speed, Turn, Remaining, Radius, Edge;
    }

    internal partial class DroneCombatSystem
    {
        private uint _launchId;

        private void Launch(ref PulseEvent shot, TankStats stats, DynamicBuffer<MissileFlight> flights)
        {
            shot.Phase = MissilePhase.Launch;
            shot.LaunchId = ++_launchId;
            float3 forward = math.normalizesafe(shot.To-shot.From,new float3(0,0,1));
            flights.Add(new MissileFlight
            {
                Shot = shot, Position = shot.From, LastPoint = shot.To,
                Forward = math.normalizesafe(forward+new float3(0,.85f,0),forward),
                Speed = stats.Speed, Turn = stats.Turn, Remaining = stats.Lifetime,
                Radius = stats.Radius, Edge = stats.Edge
            });
        }

        private void Fly(DynamicBuffer<MissileFlight> flights, DynamicBuffer<PulseEvent> events,
            NativeArray<Entity> units, float delta)
        {
            var em = EntityManager;
            for (int i=flights.Length-1; i>=0; i--)
            {
                var f = flights[i];
                var target = f.Shot.Target;
                if (em.HasComponent<Combatant>(target))
                {
                    var c = em.GetComponentData<Combatant>(target);
                    if (c.Health>0 && c.Hostile!=f.Shot.Hostile)
                        f.LastPoint = em.GetComponentData<LocalTransform>(target).TransformPoint(c.CoreLocal);
                }
                // Preserve the last observed point after death, including the ECS entity version.
                float dt = math.min(delta,f.Remaining);
                f.Remaining -= dt;
                var aim = math.normalizesafe(f.LastPoint-f.Position,f.Forward);
                f.Forward = Vector3.RotateTowards(f.Forward,aim,f.Turn*dt,0);
                float step = f.Speed*dt;
                float3 next = f.Position + f.Forward*step;
                // Sweep the entire frame in 3D, truncating at the nearest solid surface.
                float t = math.clamp(math.dot(f.LastPoint-f.Position,f.Forward),0,step);
                float3 nearest = f.Position+f.Forward*t;
                bool contact = math.distancesq(nearest,f.LastPoint)<=.32f*.32f;
                if (contact) next = nearest;
                bool blocked = !ClearSegment(f.Position,next,out var end);
                f.Position = end;
                if (!blocked && !contact && f.Remaining>0)
                {
                    flights[i] = f;
                    continue;
                }

                flights.RemoveAtSwapBack(i);
                var burst = f.Shot;
                burst.Phase = MissilePhase.Burst;
                burst.To = end;
                burst.Radius = f.Radius;
                events.Add(burst);
                // One visit per living root, only on detonation. The roster is 20 units.
                foreach (var victim in units)
                {
                    var c = em.GetComponentData<Combatant>(victim);
                    if (c.Hostile==burst.Hostile || c.Health<=0) continue;
                    var core = em.GetComponentData<LocalTransform>(victim).TransformPoint(c.CoreLocal);
                    float d = math.distance(end,core);
                    if (d>f.Radius || !Clear(end-f.Forward*.015f,core)) continue;
                    var hit = burst;
                    hit.Phase = MissilePhase.Splash;
                    hit.Target = victim;
                    hit.VictimId = em.GetComponentData<UnitId>(victim).Value;
                    hit.From = end;
                    hit.To = core;
                    hit.Damage = (int)math.round(burst.Damage*math.lerp(1,f.Edge,d/f.Radius));
                    if (hit.Damage>0) events.Add(hit);
                }
            }
        }
    }
}
