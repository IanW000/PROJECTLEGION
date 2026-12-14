using System.Collections.Generic;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ProjectLegion.Showcase
{
    // Mesh references and rotor pivots are shared by both aircraft.
    internal sealed class GunshipView
    {
        private readonly List<(Mesh mesh,Matrix4x4 transform,int blade)> _parts = new();
        private readonly Material _hull, _friendly, _enemy;
        private readonly Matrix4x4 _fit;
        private readonly Mesh _box;
        private readonly List<Entity> _wing = new(2);

        internal GunshipView(GameObject prefab, Material hull)
        {
            if (!prefab || !hull)
            {
                Debug.LogError("Air Support requires Helicopter_001 and Military_base.");
                return;
            }
            _hull = hull;
            _box = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            Material Paint(Color tint)
            {
                var mat = new Material(hull) { color=tint };
                mat.SetTexture("_BaseMap",Texture2D.whiteTexture);
                return mat;
            }
            _friendly=Paint(new Color32(112,255,135,255));
            _enemy=Paint(new Color32(255,80,35,255));
            Bounds bounds=default;
            foreach (var filter in prefab.GetComponentsInChildren<MeshFilter>())
            {
                var mesh=filter.sharedMesh;
                if (!mesh) continue;
                var local=prefab.transform.worldToLocalMatrix*filter.transform.localToWorldMatrix;
                int blade=filter.name.StartsWith("Blade_001") ? 1 : filter.name.StartsWith("Blade_002") ? 2 : 0;
                _parts.Add((mesh,local,blade));
                var b=mesh.bounds;
                for (int i=0;i<8;i++)
                    bounds.Encapsulate(local.MultiplyPoint3x4(new Vector3(
                        (i&1)==0 ? b.min.x:b.max.x,(i&2)==0 ? b.min.y:b.max.y,(i&4)==0 ? b.min.z:b.max.z)));
            }
            float span=Mathf.Max(bounds.size.x,bounds.size.z);
            if (span<.001f) { Debug.LogError("Missing Helicopter_001 meshes."); return; }
            _fit=Matrix4x4.Scale(Vector3.one*(2*GunshipFlight.Radius/span))*Matrix4x4.Translate(-bounds.center);
        }

        internal void Add(EntityManager em,Entity e,AirStats air)
        {
            DronePaint.HideBeacon(em,e);
            // Ground navigation never owns the flight destination or projects this unit onto the basin.
            em.RemoveComponent<SquadNavigation>(e);
            em.RemoveComponent<UnitNavigationState>(e);
            em.SetComponentEnabled<UnitMoveTarget>(e,false);
            var pose=em.GetComponentData<LocalTransform>(e);
            pose.Position.y=BasinSurface.Height(pose.Position.xz)+air.Clearance;
            em.SetComponentData(e,pose);
            em.AddComponentData(e,new GunshipFlight { Goal=pose.Position.xz });
            _wing.Add(e);
        }

        internal void Draw(EntityManager em,float time)
        {
            if (!_hull) return;
            var paint=new RenderParams(_hull) { shadowCastingMode=ShadowCastingMode.On, receiveShadows=true };
            foreach (var unit in _wing)
            {
                if (!em.HasComponent<GunshipFlight>(unit)) continue;
                var pose=em.GetComponentData<LocalTransform>(unit);
                Vector3 position=pose.Position;
                position.y+=.045f*Mathf.Sin(time*2.5f+unit.Index);
                var root=Matrix4x4.TRS(position,pose.Rotation,Vector3.one);
                foreach (var part in _parts)
                {
                    var model=root*_fit*part.transform;
                    if (part.blade!=0)
                    {
                        Vector3 pivot=model.GetColumn(3);
                        Vector3 axis=part.blade==1 ? Vector3.up : root.MultiplyVector(Vector3.right);
                        model=Matrix4x4.Translate(pivot)*Matrix4x4.Rotate(Quaternion.AngleAxis(time*850,axis))*
                            Matrix4x4.Translate(-pivot)*model;
                    }
                    for (int i=0;i<part.mesh.subMeshCount;i++) Graphics.RenderMesh(paint,part.mesh,i,model);
                }
                var accent=new RenderParams(em.GetComponentData<Combatant>(unit).Hostile ? _enemy : _friendly);
                for (int side=-1;side<=1;side+=2)
                    Graphics.RenderMesh(accent,_box,0,root*Matrix4x4.TRS(new Vector3(side*.28f,-.08f,.3f),
                        Quaternion.identity,new Vector3(.18f,.14f,.55f)));
            }
        }

        internal void Release()
        {
            Object.Destroy(_friendly);
            Object.Destroy(_enemy);
        }
    }
}
