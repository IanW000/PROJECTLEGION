using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ProjectLegion.Showcase
{
    internal sealed class TitanView
    {
        private readonly Mesh _cube=Resources.GetBuiltinResource<Mesh>("Cube.fbx");
        private readonly Mesh _plate;
        private readonly Matrix4x4 _fit;
        private readonly Material _hull, _armor, _joint, _stripe;
        private readonly Entity _unit;
        internal static readonly float3 Muzzle=new(.61f,2.46f,1.06f);

        internal TitanView(GameObject source, Material hull,Entity unit,bool hostile)
        {
            _unit=unit;
            _hull=hull;
            foreach(var part in source.GetComponentsInChildren<MeshFilter>())
            {
                if(!part.sharedMesh || part.name.StartsWith("Tank_gun")) continue;
                if(!_plate || part.name.StartsWith("Tank_tower")) _plate=part.sharedMesh;
            }
            if(_plate)
            {
                var bounds=_plate.bounds;
                _fit=Matrix4x4.Scale(new Vector3(1.64f/bounds.size.x,.74f/bounds.size.y,1.12f/bounds.size.z))*
                    Matrix4x4.Translate(-bounds.center);
            }
            Material Paint(Color color)
            {
                var mat=new Material(hull) { color=color };
                mat.SetTexture("_BaseMap",Texture2D.whiteTexture);
                return mat;
            }
            _joint=Paint(new Color32(36,43,54,255));
            _armor=Paint(new Color32(144,128,98,255));
            _stripe=Paint(hostile ? new Color32(255,80,35,255) : new Color32(112,255,135,255));
        }

        internal void Draw(EntityManager em)
        {
            if(!em.HasComponent<TitanWalker>(_unit)) return;
            var b=em.GetComponentData<TitanWalker>(_unit);
            var pose=em.GetComponentData<LocalTransform>(_unit);
            var root=Matrix4x4.TRS(pose.Position,pose.Rotation,Vector3.one);
            float phase=b.Stride*Mathf.PI/.74f;
            float swing=Mathf.Clamp01(b.Speed/1.1f);
            void Box(Matrix4x4 frame,Material mat,Vector3 p,Vector3 size,float tilt=0)
            {
                Graphics.RenderMesh(new RenderParams(mat),_cube,0,frame*Matrix4x4.TRS(p,Quaternion.Euler(tilt,0,0),size));
            }
            for(int s=-1;s<=1;s+=2)
            {
                float z=.37f*s*Mathf.Cos(phase)*swing;
                Vector3 foot=new Vector3(.53f*s,0,z);
                Vector3 world=root.MultiplyPoint3x4(foot);
                foot.y=BasinSurface.Height(new float2(world.x,world.z))-pose.Position.y+
                    Mathf.Max(0,s*Mathf.Sin(phase))*.24f*swing;
                var sole=Matrix4x4.TRS(world+Vector3.up*foot.y,BasinSurface.Tilt(world)*(Quaternion)pose.Rotation,Vector3.one);
                Box(sole,_joint,new(0,.13f,0),new(.59f,.26f,.78f));
                Box(sole,_armor,new(0,.26f,.17f),new(.54f,.18f,.46f),10);
                var knee=new Vector3(.53f*s,.89f+foot.y*.55f,.23f+z*.55f);
                var hip=new Vector3(s*.47f,1.52f,0);
                void Link(Vector3 a,Vector3 end,float width,Material mat)
                {
                    var part=Matrix4x4.TRS((a+end)*.5f,Quaternion.FromToRotation(Vector3.up,end-a),
                        new Vector3(width,Vector3.Distance(a,end)+.1f,width));
                    Graphics.RenderMesh(new RenderParams(mat),_cube,0,root*part);
                }
                Link(foot+Vector3.up*.28f,knee,.38f,_armor);
                Link(knee,hip,.42f,_joint);
                Box(root,_joint,knee,new(.5f,.34f,.5f));
                Box(root,_stripe,knee+Vector3.forward*.26f,new(.36f,.085f,.03f));
                Box(root,_armor,new(s*.83f,1.9f,-.05f),new(.46f,.78f,.79f),-10);
                Box(root,_stripe,new(s*.83f,2.04f,.36f),new(.42f,.15f,.05f),-10);
            }
            Box(root,_joint,new(0,1.55f,0),new(1.42f,.46f,.86f));
            if(_plate) Graphics.RenderMesh(new RenderParams(_hull),_plate,0,root*Matrix4x4.Translate(new Vector3(0,1.99f,0))*_fit);
            Box(root,_armor,new(-.24f,2.4f,.08f),new(.9f,.62f,.99f),-12);
            Box(root,_joint,new(-.24f,2.44f,.56f),new(.83f,.32f,.18f),-12);
            Box(root,_stripe,new(-.24f,2.45f,.65f),new(.65f,.12f,.05f),-12);
            Box(root,_joint,new(.61f,2.46f,.17f),new(.49f,.48f,1.76f));
            Box(root,_armor,new(.61f,2.46f,-.21f),new(.65f,.65f,.96f));
            Box(root,_stripe,new(.61f,2.46f,.81f),new(.53f,.52f,.11f));
            Box(root,_stripe,Muzzle,new(.28f,.28f,.04f));
        }

        internal void Release()
        {
            Object.Destroy(_joint);
            Object.Destroy(_armor);
            Object.Destroy(_stripe);
        }
    }
}
