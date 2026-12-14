using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    internal struct TitanStep : IBufferElementData { internal float2 Point; }

    // The Titan scenario deploys exactly one heavy body. Ground jobs read this
    // snapshot before the walker checks their final positions and takes its step.
    internal struct TitanWalker : IComponentData
    {
        internal float2 Center;
        internal float Radius, Speed, Stride, Wait;
        internal int Index;
        internal long Generation;
        internal bool Moving, Blocked;
        internal Entity Charging;
        internal double Started;

        internal bool Reject(float2 from, float2 to, float diameter)
        {
            if (Radius<=0) return false;
            float limit=Radius+.5f*diameter;
            float2 step=to-from;
            float t=math.saturate(math.dot(Center-from,step)/math.max(1e-8f,math.lengthsq(step)));
            return math.distancesq(Center,from+t*step)<limit*limit &&
                !(t==0 && math.distancesq(to,Center)>math.distancesq(from,Center));
        }
    }

    internal partial class DroneCombatSystem
    {
        // The basin's one-metre cells have whole-cell clearance for a 0.5 m agent.
        // Require the surrounding footprint to be connected too, including cliff edges.
        internal static bool WideCell(NavigationGrid grid,int2 cell,float radius)
        {
            int pad=(int)math.ceil((radius-.5f)/grid.CellSize);
            for(int y=-pad;y<=pad;y++)
            for(int x=-pad;x<=pad;x++)
            {
                int2 p=cell+new int2(x,y);
                if (!grid.TryGetNode(p,out var node) || !node.Walkable ||
                    (x<pad && !grid.IsConnected(p,0)) || (y<pad && !grid.IsConnected(p,1))) return false;
            }
            return true;
        }

        internal void OrderTitan(Entity e, Entity focus, float2 click, bool mixed)
        {
            var em=EntityManager;
            if (em.GetComponentData<Combatant>(e).Hostile) return;
            bool travel=SetOrder(e,focus);
            var body=em.GetComponentData<TitanWalker>(e);
            body.Charging=Entity.Null;
            body.Index=0;
            body.Wait=body.Speed=0;
            body.Moving=body.Blocked=false;
            var route=em.GetBuffer<TitanStep>(e);
            route.Clear();
            if (travel)
            {
                var grid=World.GetExistingSystemManaged<UnitNavigationSystem>()?.RecoveryGrid;
                body.Moving=grid is { AcceptsQueries:true } &&
                    PlanTitan(grid,body,click,mixed,focus!=Entity.Null,route);
                body.Blocked=!body.Moving;
                if(body.Moving) body.Generation=grid.Generation;
            }
            em.SetComponentData(e,body);
        }

        private static bool PlanTitan(NavigationGrid grid,TitanWalker body,float2 click,bool mixed,
            bool focus,DynamicBuffer<TitanStep> route)
        {
            if (!grid.TryWorldToCell(body.Center,out var start) || !WideCell(grid,start,body.Radius)) return false;
            var goal=click;
            if (focus) goal+=math.normalizesafe(body.Center-click)*2.5f;
            else if(mixed) goal.x+=body.Center.x<click.x ? -4.5f : 4.5f;
            if (!grid.TryWorldToCell(goal,out var end)) return false;
            if (!WideCell(grid,end,body.Radius))
            {
                if(!mixed && !focus) return false;
                var goalCell=end;
                float best=float.MaxValue;
                for(int y=-3;y<=3;y++)
                for(int x=-3;x<=3;x++)
                {
                    var p=end+new int2(x,y);
                    float cost=math.distancesq(grid.Center(p),goal);
                    if(cost>=best || !WideCell(grid,p,body.Radius)) continue;
                    best=cost;
                    goalCell=p;
                }
                if(best==float.MaxValue) return false;
                end=goalCell;
            }

            // One bounded search per player order. Never edit the shared grid.
            using var wide=new NavigationGrid(grid.Size,grid.Origin,grid.CellSize);
            wide.CopyFrom(grid);
            for(int y=0;y<grid.Size.y;y++)
            for(int x=0;x<grid.Size.x;x++)
            {
                int2 p=new int2(x,y);
                if(grid.TryGetNode(p,out var node) && node.Walkable && !WideCell(grid,p,body.Radius))
                    wide.ExcludeOccupant(grid.Center(p),0,start);
            }
            using var finder=new NavigationPathfinder(grid.Size.x*grid.Size.y);
            var path=finder.Search(wide,start,end);
            if(path.Status!=NavigationPathStatus.Success) return false;
            for(int i=0;i<path.PathCount;i++)
            {
                int id=finder.PathNode(i);
                var p=grid.Center(new int2(id%grid.Size.x,id/grid.Size.x));
                // Already inside the verified start cell. Do not turn back to its centre on re-order.
                if(i==0 && (path.PathCount>1 || math.distance(p,body.Center)<.05f)) continue;
                route.Add(new TitanStep { Point=p });
            }
            return true;
        }

        private static bool TurnWalker(ref LocalTransform pose,float2 delta,float limit)
        {
            if(math.lengthsq(delta)<1e-6f) return true;
            float3 front=math.forward(pose.Rotation);
            float yaw=math.atan2(front.x,front.z);
            float angle=math.atan2(delta.x,delta.y)-yaw;
            angle=math.atan2(math.sin(angle),math.cos(angle));
            pose.Rotation=quaternion.RotateY(yaw+math.clamp(angle,-limit,limit));
            return math.abs(angle)<.12f;
        }

        private void Walk(Entity e,TitanStats stats,NativeArray<Entity> units,float dt)
        {
            var em=EntityManager;
            var b=em.GetComponentData<TitanWalker>(e);
            if(!b.Moving) return;
            var path=em.GetBuffer<TitanStep>(e,true);
            var grid=World.GetExistingSystemManaged<UnitNavigationSystem>()?.RecoveryGrid;
            if(grid==null || !grid.AcceptsQueries || b.Generation!=grid.Generation || b.Index>=path.Length)
            {
                b.Blocked=b.Index<path.Length;
                b.Moving=false;
            }
            else
            {
                dt=math.min(dt,.05f);
                var pose=em.GetComponentData<LocalTransform>(e);
                var delta=path[b.Index].Point-b.Center;
                float d=math.length(delta);
                bool aligned=TurnWalker(ref pose,delta,stats.Turn*dt);
                float speed=math.min(stats.Speed,math.sqrt(2*stats.Acceleration*(d+path.Length-b.Index-1)));
                b.Speed=aligned ? Mathf.MoveTowards(b.Speed,speed,stats.Acceleration*dt) : 0;
                float step=math.min(d,b.Speed*dt);
                var next=b.Center+math.normalizesafe(delta)*step;
                bool occupied=false;
                foreach(var other in units)
                {
                    if(other==e || em.HasComponent<GunshipFlight>(other)) continue;
                    if(math.distance(next,em.GetComponentData<LocalTransform>(other).Position.xz)<b.Radius+.46f)
                    { occupied=true; break; }
                }
                if(occupied)
                {
                    b.Speed=0;
                    b.Wait+=dt;
                    if(b.Wait>=2.5f) { b.Blocked=true; b.Moving=false; }
                }
                else
                {
                    b.Wait=0;
                    b.Stride+=step;
                    b.Center=next;
                    pose.Position=new float3(next.x,BasinSurface.Height(next),next.y);
                    if(d-step<.001f && ++b.Index>=path.Length) b.Moving=false;
                }
                em.SetComponentData(e,pose);
            }
            if(!b.Moving) b.Speed=0;
            em.SetComponentData(e,b);
        }

        private bool CannonReady(Entity e,ref LocalTransform pose,ref Combatant c,TitanStats stats,double now,float dt)
        {
            var em=EntityManager;
            var b=em.GetComponentData<TitanWalker>(e);
            bool fire=false;
            if(b.Moving || c.Target==Entity.Null) b.Charging=Entity.Null;
            else
            {
                var delta=em.GetComponentData<LocalTransform>(c.Target).Position.xz-pose.Position.xz;
                bool aligned=TurnWalker(ref pose,delta,stats.Turn*math.min(dt,.05f));
                em.SetComponentData(e,pose);
                if(b.Charging!=c.Target || !aligned) b.Charging=Entity.Null;
                if(aligned && now>=c.NextShot)
                {
                    if(!Visible(pose,c,c.Target,out _,out _))
                    {
                        c.Target=b.Charging=Entity.Null;
                        c.NextSearch=now+c.SearchInterval;
                    }
                    else if(b.Charging==Entity.Null)
                    {
                        b.Charging=c.Target;
                        b.Started=now;
                    }
                    else if(now-b.Started>=stats.Charge)
                    {
                        fire=true;
                        b.Charging=Entity.Null;
                    }
                }
            }
            em.SetComponentData(e,b);
            return fire;
        }
    }
}
