using System.Collections.Generic;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ProjectLegion.Showcase
{
    // Cache the prefab's rigid mesh transforms once. No live vehicle GameObjects.
    internal sealed class TankView
    {
        private readonly List<(Mesh mesh,Matrix4x4 pose)> _parts = new();
        private readonly Material _hull, _pod, _green, _red;
        private readonly Mesh _box;
        private readonly List<Entity> _units = new(3);

        internal TankView(GameObject prefab, Material hull)
        {
            if (!prefab || !hull)
            {
                Debug.LogError("Combined Arms requires the Military Free Tank_006 prefab and Military_base material.");
                return;
            }
            _hull = hull;
            _box = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            Material Paint(Color tint)
            {
                var mat = new Material(hull) { color = tint };
                mat.SetTexture("_BaseMap",Texture2D.whiteTexture);
                return mat;
            }
            _pod = Paint(new Color(.14f,.18f,.22f));
            _green = Paint(new Color32(112,255,135,255));
            _red = Paint(new Color32(255,66,25,255));
            var root = prefab.transform.worldToLocalMatrix;
            Bounds bounds = default;
            foreach (var part in prefab.GetComponentsInChildren<MeshFilter>())
            {
                if (!part.sharedMesh || part.name.StartsWith("Tank_gun")) continue;
                var pose = root*part.transform.localToWorldMatrix;
                var b = part.sharedMesh.bounds;
                if (_parts.Count==0) bounds = new Bounds(pose.MultiplyPoint3x4(b.center),Vector3.zero);
                for (int i=0; i<8; i++)
                    bounds.Encapsulate(pose.MultiplyPoint3x4(new Vector3(
                        (i&1)==0 ? b.min.x : b.max.x, (i&2)==0 ? b.min.y : b.max.y, (i&4)==0 ? b.min.z : b.max.z)));
                _parts.Add((part.sharedMesh,pose));
            }
            if (_parts.Count==0 || bounds.size.sqrMagnitude<.001f)
            {
                Debug.LogError("Tank_006 has no rigid vehicle geometry.");
                return;
            }
            // The current movement grid has a single 0.92 m diameter. Fit the hull
            // diagonal inside that circle even when two vehicles pass at an angle.
            float fit = .92f/new Vector2(bounds.size.x,bounds.size.z).magnitude;
            var normalize = Matrix4x4.Scale(new Vector3(fit,.38f/bounds.size.y,fit)) *
                Matrix4x4.Translate(-new Vector3(bounds.center.x,bounds.min.y,bounds.center.z));
            for (int i=0;i<_parts.Count;i++) _parts[i] = (_parts[i].mesh,normalize*_parts[i].pose);
        }

        internal void Add(EntityManager em, Entity unit)
        {
            DronePaint.HideBeacon(em,unit);
            _units.Add(unit);
        }

        internal void Draw(EntityManager em)
        {
            if (!_hull) return;
            foreach (var e in _units)
            {
                if (!em.HasComponent<Combatant>(e)) continue;
                var state = em.GetComponentData<Combatant>(e);
                var t = em.GetComponentData<LocalTransform>(e);
                Quaternion rotation = t.Rotation;
                var basePose = Matrix4x4.TRS(t.Position,BasinSurface.Tilt(t.Position)*rotation,Vector3.one);
                var hp = new RenderParams(_hull) { shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On, receiveShadows = true };
                foreach (var part in _parts)
                    for (int i=0;i<part.mesh.subMeshCount;i++)
                        Graphics.RenderMesh(hp,part.mesh,i,basePose*part.pose);
                var color = state.Hostile ? _red : _green;
                Box(basePose,new Vector3(0,.36f,0),new Vector3(.39f,.10f,.29f),color);
                for (int sign=-1;sign<=1;sign+=2)
                {
                    var rack = basePose*Matrix4x4.TRS(new Vector3(sign*.132f,.465f,0),
                        Quaternion.Euler(-18,0,0),Vector3.one);
                    Box(rack,Vector3.zero,new Vector3(.224f,.17f,.44f),_pod);
                    Box(rack,new Vector3(0,.085f,.04f),new Vector3(.144f,.012f,.31f),color);
                    Box(rack,new Vector3(0,0,.22f),new Vector3(.18f,.135f,.012f),color);
                }
            }
        }

        private void Box(Matrix4x4 parent,Vector3 p,Vector3 size,Material paint) =>
            Graphics.RenderMesh(new RenderParams(paint),_box,0,parent*Matrix4x4.TRS(p,Quaternion.identity,size));

        internal void Release()
        {
            Object.Destroy(_pod);
            Object.Destroy(_green);
            Object.Destroy(_red);
        }
    }
}
