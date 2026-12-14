using System.Collections.Generic;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ProjectLegion.Showcase
{
    // Six presentation-only skeletons. The Robert FBX has no locomotion or strike clips.
    internal sealed class AssaultView
    {
        private readonly GameObject _model;
        private readonly Material _green, _red;
        private readonly List<Rig> _rigs = new(6);

        internal AssaultView(GameObject model, Material material)
        {
            if (!model || !material)
            {
                Debug.LogError("Mixed deployment needs the Robert FBX and its URP material.");
                return;
            }
            _model = model;
            _green = new Material(material) { color = new Color(.46f,1,.58f) };
            _red = new Material(material) { color = new Color(1,.32f,.15f) };
        }

        internal void Add(EntityManager em, Entity unit, bool hostile)
        {
            DronePaint.HideBeacon(em,unit);
            if (!_model) return;
            _rigs.Add(new Rig(unit,_model,hostile ? _red : _green,em.GetComponentData<LocalTransform>(unit)));
        }

        internal void Strike(Entity source, double now)
        {
            foreach (var rig in _rigs)
                if (rig.Unit == source) rig.HitAt = now;
        }

        internal void Update(EntityManager em, double now)
        {
            for (int i=_rigs.Count-1; i>=0; i--)
            {
                var rig = _rigs[i];
                if (em.HasComponent<Combatant>(rig.Unit))
                    rig.Pose(em.GetComponentData<LocalTransform>(rig.Unit),now);
                else
                {
                    Object.Destroy(rig.Root.gameObject);
                    _rigs.RemoveAt(i);
                }
            }
        }

        internal void Release()
        {
            foreach (var rig in _rigs) if (rig.Root) Object.Destroy(rig.Root.gameObject);
            Object.Destroy(_green);
            Object.Destroy(_red);
        }

        private sealed class Rig
        {
            internal readonly Entity Unit;
            internal readonly Transform Root;
            internal double HitAt = -1;
            private readonly Transform _body;
            private readonly Vector3 _rest;
            private readonly Limb[] _sides = new Limb[2];
            private float _phase, _stride;

            internal Rig(Entity unit, GameObject model, Material material, LocalTransform pose)
            {
                Unit = unit;
                Root = new GameObject("Assault Robot").transform;
                _body = Object.Instantiate(model,Root,false).transform;
                foreach (var animator in _body.GetComponentsInChildren<Animator>())
                {
                    animator.applyRootMotion = false;
                    animator.enabled = false;
                }
                var bones = _body.GetComponentsInChildren<Transform>(true);
                _sides[0] = new Limb(bones,".L");
                _sides[1] = new Limb(bones,".R");
                if (_sides[0].Arm && _sides[1].Arm)
                {
                    Vector3 forward = Vector3.Cross(_sides[1].Arm.position-_sides[0].Arm.position,Vector3.up);
                    if (forward.sqrMagnitude > .000001f)
                        _body.rotation = Quaternion.Inverse(Quaternion.LookRotation(forward))*_body.rotation;
                }
                // Measure the posed mesh once. Imported skinned culling bounds may include unused space.
                Bounds bounds = default;
                var baked = new Mesh();
                foreach (var skin in _body.GetComponentsInChildren<SkinnedMeshRenderer>())
                {
                    skin.sharedMaterial = material;
                    skin.BakeMesh(baked);
                    foreach (var vertex in baked.vertices)
                    {
                        var p = skin.transform.TransformPoint(vertex);
                        if (bounds.size == Vector3.zero) bounds = new Bounds(p,Vector3.one*.0001f);
                        else bounds.Encapsulate(p);
                    }
                }
                Object.Destroy(baked);
                if (bounds.size.y < .001f) Debug.LogError("Missing Robert skinned geometry",_body);
                float scale = 1.8f/Mathf.Max(.001f,bounds.size.y);
                _body.localScale *= scale;
                _rest = (_body.position-new Vector3(bounds.center.x,bounds.min.y,bounds.center.z))*scale;
                Root.position = pose.Position;
                Pose(pose,0);
            }

            internal void Pose(LocalTransform pose, double now)
            {
                Vector3 p = pose.Position;
                float travel = Vector3.Distance(p,Root.position);
                _phase += travel*5;
                _stride = Mathf.MoveTowards(_stride,travel>.0005f ? 1 : 0,Time.deltaTime*10);
                float strike = Mathf.Clamp01(1-(float)(now-HitAt)/.32f);
                Root.SetPositionAndRotation(p,pose.Rotation);
                float swing = Mathf.Sin(_phase)*_stride;
                _body.localPosition = _rest+Vector3.up*(.012f*(1+Mathf.Sin((float)now*3))+.045f*swing*swing)
                    + Vector3.forward*(.16f*strike);
                _sides[0].Animate(Root,swing,0);
                _sides[1].Animate(Root,-swing,strike);
            }
        }

        private sealed class Limb
        {
            internal readonly Transform Arm;
            private readonly Transform _elbow, _hand, _leg, _knee;
            internal Limb(Transform[] bones,string side)
            {
                foreach (var bone in bones)
                {
                    if (bone.name=="Arm0"+side) Arm=bone;
                    if (bone.name=="Arm1"+side) _elbow=bone;
                    if (bone.name=="Hand0"+side) _hand=bone;
                    if (bone.name=="Leg0"+side) _leg=bone;
                    if (bone.name=="Leg1"+side) _knee=bone;
                }
            }

            internal void Animate(Transform root,float swing,float strike)
            {
                Aim(_leg,_knee,root.forward*(.42f*swing)-Vector3.up);
                Aim(Arm,_elbow,root.forward*(strike-.36f*swing)-Vector3.up*(1-strike));
                Aim(_elbow,_hand,root.forward-Vector3.up*(.65f*(1-strike)));
            }

            private static void Aim(Transform bone,Transform tip,Vector3 direction)
            {
                if (!bone || !tip) return;
                bone.rotation = Quaternion.FromToRotation(tip.position-bone.position,direction)*bone.rotation;
            }
        }
    }
}
