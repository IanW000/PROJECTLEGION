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
        private readonly Plane[] _planes = new Plane[6];
        private Vector2[] _outline = new Vector2[16], _scratch = new Vector2[16];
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

        // Clip the field against the camera frustum at the rig's reference elevation.
        // Half-plane clipping also works for rays pointing above the horizon.
        internal int ViewPolygon()
        {
            GeometryUtility.CalculateFrustumPlanes(_camera,_planes);
            // The bottom HUD hides the lower strip of the gameplay viewport.
            if (PrototypeInputGate.CombatPanel)
            {
                float top=PrototypeInputGate.CombatPanel.TransformPoint(0,PrototypeInputGate.CombatPanel.rect.height,0).y;
                float v=Mathf.Clamp01((top-_camera.pixelRect.yMin)/_camera.pixelHeight);
                var left=_camera.ViewportToWorldPoint(new Vector3(0,v,1));
                var right=_camera.ViewportToWorldPoint(new Vector3(1,v,1));
                var far=_camera.ViewportToWorldPoint(new Vector3(0,v,2));
                _planes[2]=new Plane(left,far,right);
            }
            float elevation=_rig ? _rig.transform.position.y : 0;
            _outline[0]=_field.min;
            _outline[1]=new Vector2(_field.xMin,_field.yMax);
            _outline[2]=_field.max;
            _outline[3]=new Vector2(_field.xMax,_field.yMin);
            int count=4;
            foreach(var plane in _planes)
            {
                if(count==0) break;
                int next=0;
                Vector2 a=_outline[count-1];
                float da=plane.GetDistanceToPoint(new Vector3(a.x,elevation,a.y));
                for(int i=0;i<count;i++)
                {
                    var b=_outline[i];
                    float db=plane.GetDistanceToPoint(new Vector3(b.x,elevation,b.y));
                    if ((da>=0)!=(db>=0)) _scratch[next++]=Vector2.Lerp(a,b,da/(da-db));
                    if(db>=0) _scratch[next++]=b;
                    a=b;
                    da=db;
                }
                (_outline,_scratch)=(_scratch,_outline);
                count=next;
            }
            return count;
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
