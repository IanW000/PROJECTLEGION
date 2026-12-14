using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace ProjectLegion.Gameplay
{
    // North is +Z. Terrain and cover are static for the lifetime of one encounter.
    [RequireComponent(typeof(CanvasRenderer))]
    internal sealed class TacticalMap : MaskableGraphic
    {
        private World _world;
        private Entity[] _roster;
        private Camera _camera;
        private RtsCameraController _rig;
        private Rect _field;
        private Texture2D _terrain;
        private float _refresh;
        private readonly Vector2[] _outline = new Vector2[4];
        private readonly UIVertex[] _quad = new UIVertex[4];
        private static readonly Color32 Friendly = new(112,255,135,255);
        private static readonly Color32 Hostile = new(255,79,60,255);
        private static readonly Color32 Shadow = new(9,16,24,241);
        private static readonly Color32 View = new(157,231,255,245);
        internal bool Dragging { get; private set; }

        internal void Bind(World world, Entity[] roster)
        {
            raycastTarget=false;
            _world=world;
            _roster=roster;
            _camera=Camera.main;
            if (_camera) _rig=_camera.GetComponentInParent<RtsCameraController>();
            PrototypeInputGate.Map=this;
        }

        protected override void OnDisable()
        {
            Dragging=false;
            base.OnDisable();
        }

        protected override void OnDestroy()
        {
            if (PrototypeInputGate.Map==this) PrototypeInputGate.Map=null;
            if (_terrain) Destroy(_terrain);
            base.OnDestroy();
        }

        private void Update()
        {
            if (!Dragging) return;
            var mouse=Mouse.current;
            if (PrototypeInputGate.MissionLocked || mouse==null || !mouse.leftButton.isPressed || !Application.isFocused ||
                PrototypeInputGate.ResetPending || Cursor.lockState==CursorLockMode.Locked || !_rig)
            {
                Dragging=false;
                return;
            }
            Pan(mouse.position.ReadValue());
        }

        private void LateUpdate()
        {
            if (_world==null || !_world.IsCreated || !_camera) return;
            if (!_terrain)
            {
                var grid=_world.GetExistingSystemManaged<UnitNavigationSystem>()?.RecoveryGrid;
                if (grid is not { AcceptsQueries:true }) return;
                BuildTerrain(grid,_world.GetExistingSystemManaged<DroneCombatSystem>().Cover);
            }
            if (Time.unscaledTime<_refresh) return;
            _refresh=Time.unscaledTime+1f/30;
            SetVerticesDirty();
        }

        private void BuildTerrain(NavigationGrid grid,BoxCollider[] cover)
        {
            _field=new Rect((Vector2)grid.Origin,(Vector2)((float2)grid.Size*grid.CellSize));
            var frame=(RectTransform)transform.parent;
            var size=frame.rect.size;
            float scale=Mathf.Min(size.x/_field.width,size.y/_field.height);
            rectTransform.sizeDelta=_field.size*scale;
            frame.anchoredPosition+=(size-rectTransform.sizeDelta)*.5f;
            frame.sizeDelta=rectTransform.sizeDelta;
            const int samples=3;
            int w=grid.Size.x*samples, h=grid.Size.y*samples;
            var pixels=new Color32[w*h];
            for (int y=0;y<h;y++)
            for (int x=0;x<w;x++)
            {
                var point=Rect.NormalizedToPoint(_field,new Vector2((x+.5f)/w,(y+.5f)/h));
                float height=BasinSurface.Height(point);
                grid.TryGetNode(new int2(x/samples,y/samples),out var node);
                var color=Color.Lerp(new Color32(77,65,52,255),new Color32(157,123,79,255),height/6);
                if (!node.Walkable) color=Color.Lerp(color,new Color32(30,30,37,255),.8f);
                else if (height>0 && height<6) color=Color.Lerp(color,new Color32(229,182,112,255),.35f);
                float tint=(x%36==0 || y%36==0) ? 1.15f : 1;
                pixels[y*w+x]=new Color(color.r*tint,color.g*tint,color.b*tint);
            }
            foreach (var box in cover)
            {
                if (!box || !box.enabled || !box.gameObject.activeInHierarchy) continue;
                var bounds=box.bounds;
                Vector2 lo=ToUV(new Vector2(bounds.min.x,bounds.min.z));
                Vector2 hi=ToUV(new Vector2(bounds.max.x,bounds.max.z));
                bool rock=box.name.IndexOf("rock",System.StringComparison.OrdinalIgnoreCase)>=0 ||
                    box.name.StartsWith("Ridge",System.StringComparison.Ordinal);
                for(int y=(int)(lo.y*h);y<hi.y*h && y<h;y++)
                for(int x=(int)(lo.x*w);x<hi.x*w && x<w;x++)
                {
                    var point=Rect.NormalizedToPoint(_field,new Vector2((x+.5f)/w,(y+.5f)/h));
                    var ray=new Ray(new Vector3(point.x,bounds.max.y+1,point.y),Vector3.down);
                    if(box.Raycast(ray,out _,bounds.size.y+2))
                        pixels[y*w+x]=rock ? new Color32(108,84,62,255) : new Color32(109,138,151,255);
                }
            }
            _terrain=new Texture2D(w,h,TextureFormat.RGBA32,false)
                { name="Basin relief",wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear };
            _terrain.SetPixels32(pixels);
            _terrain.Apply(false,true);
            frame.GetComponent<RawImage>().texture=_terrain;
        }

        internal Vector2 ToUV(Vector2 xz) => Rect.PointToNormalized(_field,xz);
        private Vector2 Local(Vector2 xz) => Rect.NormalizedToPoint(rectTransform.rect,ToUV(xz));

        internal bool ContainsPoint(Vector2 screen) => _terrain && isActiveAndEnabled &&
            RectTransformUtility.RectangleContainsScreenPoint(rectTransform,screen);

        internal Vector2 WorldXZ(Vector2 screen)
        {
            RectTransformUtility.ScreenPointToLocalPointInRectangle(rectTransform,screen,null,out var p);
            var uv=Rect.PointToNormalized(rectTransform.rect,p);
            // The maximum field boundary belongs to the first cell outside the grid.
            return Vector2.Min(_field.max-Vector2.one*.001f,Rect.NormalizedToPoint(_field,uv));
        }

        internal bool BeginPan(Vector2 screen)
        {
            if (PrototypeInputGate.MissionLocked || !ContainsPoint(screen) || !_rig || !_rig.isActiveAndEnabled || PrototypeInputGate.ResetPending) return false;
            Dragging=true;
            Pan(screen);
            return true;
        }

        private void Pan(Vector2 screen) => _rig.FocusMap(WorldXZ(screen));

        // Use the screen centre and near half of the unobstructed view. The far
        // perspective corners exaggerate the size of a conventional map rectangle.
        internal int ViewPolygon()
        {
            float bottom=0;
            if (PrototypeInputGate.CombatPanel)
            {
                var panel=PrototypeInputGate.CombatPanel;
                float top=panel.TransformPoint(0,panel.rect.height,0).y;
                bottom=Mathf.Clamp01((top-_camera.pixelRect.yMin)/_camera.pixelHeight);
            }
            float mid=(1+bottom)*.5f;
            var plane=new Plane(Vector3.up,Vector3.up*(_rig ? _rig.transform.position.y : 0));
            var centerRay=_camera.ViewportPointToRay(new Vector3(.5f,mid));
            var sideRay=_camera.ViewportPointToRay(new Vector3(1,mid));
            var nearRay=_camera.ViewportPointToRay(new Vector3(.5f,bottom));
            if (!plane.Raycast(centerRay,out float d) || !plane.Raycast(sideRay,out float s) ||
                !plane.Raycast(nearRay,out float n)) return 0;

            var hit=centerRay.GetPoint(d);
            var center=new Vector2(hit.x,hit.z);
            // Camera-local distances are invariant under yaw. Clip only after sizing.
            var half=new Vector2(Vector3.Distance(hit,sideRay.GetPoint(s)),
                Vector3.Distance(hit,nearRay.GetPoint(n)));
            var lo=Vector2.Max(_field.min,center-half);
            var hi=Vector2.Min(_field.max,center+half);
            if (hi.x<=lo.x || hi.y<=lo.y) return 0;
            _outline[0]=lo;
            _outline[1]=new Vector2(lo.x,hi.y);
            _outline[2]=hi;
            _outline[3]=new Vector2(hi.x,lo.y);
            return 4;
        }

        private void Quad(VertexHelper vh,Vector2 p,Vector2 x,Vector2 y,Color32 tint)
        {
            for(int i=0;i<4;i++)
            {
                _quad[i]=UIVertex.simpleVert;
                _quad[i].position=p+(i>=2 ? x : -x)+(i==1 || i==2 ? y : -y);
                _quad[i].color=tint;
            }
            vh.AddUIVertexQuad(_quad);
        }

        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            if (!_terrain || !_camera || _world==null || !_world.IsCreated) return;
            int count=ViewPolygon();
            for(int i=0;i<count;i++)
            {
                var a=Local(_outline[i]);
                var b=Local(_outline[(i+1)%count]);
                var half=(b-a)*.5f;
                Quad(vh,(a+b)*.5f,half,new Vector2(-half.y,half.x).normalized*.57f,View);
            }
            var em=_world.EntityManager;
            foreach(var unit in _roster)
            {
                if(!em.HasComponent<Combatant>(unit) || !em.HasComponent<LocalTransform>(unit)) continue;
                var c=em.GetComponentData<Combatant>(unit);
                if(c.Health<=0) continue;
                Vector2 p=Local(em.GetComponentData<LocalTransform>(unit).Position.xz);
                bool selected=!c.Hostile && em.HasComponent<UnitSelected>(unit) && em.IsComponentEnabled<UnitSelected>(unit);
                var x=c.Air ? new Vector2(1.35f,1.35f) : Vector2.right*(c.Titan ? 2.1f : 1.01f);
                var y=new Vector2(-x.y,x.x);
                Quad(vh,p,x*1.45f,y*1.45f,selected ? new Color32(255,231,136,255) : Shadow);
                Quad(vh,p,x,y,c.Hostile ? Hostile : Friendly);
            }
        }
    }
}
