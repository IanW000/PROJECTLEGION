using Unity.Entities;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.InputSystem;

namespace ProjectLegion.Gameplay
{
    // One UI mesh per slot, independent of font glyph coverage.
    internal sealed class RankStars : MaskableGraphic
    {
        private int _rank;
        internal void Show(int rank)
        {
            if (_rank == rank) return;
            _rank = rank;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            var r = rectTransform.rect;
            float radius = r.height*.5f;
            for (int i=0; i<_rank; i++)
            {
                Vector2 center = r.center + Vector2.right*((i-(_rank-1)*.5f)*radius*2.2f);
                int start = vh.currentVertCount;
                vh.AddVert(center,color,Vector2.zero);
                for (int j=0; j<10; j++)
                {
                    float angle = j*Mathf.PI*.2f;
                    float size = j%2==0 ? radius : radius*.45f;
                    vh.AddVert(center+new Vector2(Mathf.Sin(angle),Mathf.Cos(angle))*size,color,Vector2.zero);
                    vh.AddTriangle(start,start+1+j,start+1+(j+1)%10);
                }
            }
        }
    }

    // Created only by the combat encounter. The roster is fixed, selection is read directly from ECS.
    internal sealed class CombatHud : MonoBehaviour
    {
        private static readonly Color Green = new Color32(112,255,135,255);
        private static readonly Color Red = new Color32(255,116,76,255);
        private static readonly Color Steel = new Color32(148,177,195,255);
        private static readonly Color Plate = new Color32(23,36,49,255);
        private static readonly Color Ink = new Color32(8,16,25,246);
        private World _world;
        private Entity[] _units;
        private UnitSelectionSystem _selection;
        private Font _font;
        private RectTransform _panel;
        private Text _count, _name, _status, _stats, _hp, _action, _alternate, _heading;
        private Image _bar, _accent;
        private readonly Image[] _slots = new Image[12];
        private readonly Image[] _portrait = new Image[5];
        private static readonly Color Gold = new Color32(255,205,78,255);
        private Text _group;
        private readonly Image[] _frames = new Image[12];
        private readonly Entity[] _members = new Entity[12];
        private readonly RankStars[] _ranks = new RankStars[12];
        private RankStars _primaryStars;
        private Text _rankLabel;
        private int _shownKills = -1;
        private static readonly string[] Titles = { "RECRUIT", "VETERAN", "ELITE", "ACE" };

        private RankStars Stars(float x,float y,float width,float height)
        {
            var stars = Place(_panel,"Rank",x,y,width,height).gameObject.AddComponent<RankStars>();
            stars.raycastTarget = false;
            stars.color = Gold;
            return stars;
        }

        private Entity _choice;
        private Entity _shown;
        internal Entity Primary => _shown;
        internal int Count => _lastCount;
        internal Entity Pulse { get; private set; }
        internal float PulseUntil { get; private set; }
        private int _lastCount = -1, _lastHealth = -1;

        internal static RectTransform Place(Transform parent, string label, float x, float y, float w, float h)
        {
            var rect = new GameObject(label, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.SetParent(parent,false);
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.zero;
            rect.anchoredPosition = new Vector2(x,y);
            rect.sizeDelta = new Vector2(w,h);
            return rect;
        }

        internal static Image Strip(Transform parent, float x, float y, float w, float h, Color color)
        {
            var image = Place(parent,"Plate",x,y,w,h).gameObject.AddComponent<Image>();
            image.raycastTarget = false;
            image.color = color;
            return image;
        }

        private Text Label(float x, float y, float w, int size, string content, Color color)
        {
            var text = Place(_panel,"Label",x,y,w,size+10).gameObject.AddComponent<Text>();
            text.raycastTarget = false;
            text.font = _font;
            text.fontSize = size;
            text.alignment = TextAnchor.MiddleLeft;
            text.color = color;
            text.text = content;
            return text;
        }

        internal void Bind(World world, Entity[] units)
        {
            _world = world;
            _units = units;
            _selection = world.GetOrCreateSystemManaged<UnitSelectionSystem>();
            _font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            var root = new GameObject("Command console",typeof(RectTransform),typeof(Canvas),typeof(CanvasScaler));
            root.transform.SetParent(transform,false);
            var canvas = root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 40;
            var scaler = root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1600,900);
            scaler.matchWidthOrHeight = 0;
            _panel = Place(root.transform,"Tactical display",0,0,1600,150);
            PrototypeInputGate.CombatPanel = _panel;
            Strip(_panel,0,0,1600,150,Ink);
            Strip(_panel,0,148,1600,2,Steel);
            _accent = Strip(_panel,0,146,370,4,Green);
            Strip(_panel,370,14,2,120,Plate);
            Strip(_panel,1138,14,2,120,Plate);

            _group = Label(28,105,220,16,"01    /    FRIENDLY SQUAD",Steel);
            _count = Label(260,98,105,24,"",Green);
            for (int i=0; i<_slots.Length; i++)
            {
                int x=28+i%6*53, y=58-i/6*41;
                _frames[i]=Strip(_panel,x-2,y-2,51,40,Ink);
                Strip(_panel,x,y,47,36,Plate);
                _slots[i]=Strip(_panel,x+17,y+16,13,13,Steel);
                _slots[i].rectTransform.localRotation=Quaternion.Euler(0,0,45);
                Strip(_panel,x+7,y+19,5,6,Steel);
                Strip(_panel,x+35,y+19,5,6,Steel);
                _ranks[i]=Stars(x,y+1,47,12);
            }

            // Static drone insignia. Keep the portrait inside a single replaceable frame.
            var face = Strip(_panel,398,16,118,118,Plate).rectTransform;
            Strip(face,5,5,108,108,Ink);
            for (int i=0; i<2; i++)
            {
                _portrait[i]=Strip(face,22+i*61,34,13,43,Steel);
                _portrait[i+2]=Strip(face,26+i*43,54,23,11,Steel);
            }
            _portrait[4]=Strip(face,41,43,36,36,Green);
            _portrait[4].rectTransform.localRotation=Quaternion.Euler(0,0,45);
            Strip(face,53,55,12,12,Ink);
            _heading=Label(544,106,200,15,"",Steel);
            _rankLabel=Label(739,106,190,15,"",Gold);
            _primaryStars=Stars(783,78,76,21);
            _name=Label(544,68,332,28,"",Color.white);
            _status=Label(930,103,205,17,"",Green);
            _hp=Label(879,69,240,23,"",Color.white);
            Strip(_panel,544,52,556,9,Plate);
            _bar=Strip(_panel,544,52,556,9,Green);
            _stats=Label(544,13,580,18,"",Steel);
            Label(1157,109,234,15,"03    /    FIELD CONTROLS",Steel);
            _action=Label(1157,77,239,16,"",Color.white);
            _alternate=Label(1157,50,239,16,"",Green);
            Strip(_panel,1157,42,222,1,Plate);
            Label(1157,12,242,14,"MAP    LMB Pan    /    RMB Move",Steel);

            Strip(_panel,1399,5,182,139,Steel);
            var field=Place(_panel,"Tactical map",1401,7,178,135);
            var backdrop=field.gameObject.AddComponent<RawImage>();
            backdrop.raycastTarget=false;
            field.gameObject.AddComponent<RectMask2D>();
            Place(field,"Live contacts",0,0,178,135).gameObject.AddComponent<TacticalMap>().Bind(world,units);
        }

        private void OnDestroy()
        {
            if (PrototypeInputGate.CombatPanel == _panel) PrototypeInputGate.CombatPanel = null;
        }

        internal void Choose(int slot)
        {
            if ((uint)slot >= _members.Length || _members[slot] == Entity.Null) return;
            _choice = Pulse = _members[slot];
            PulseUntil = Time.unscaledTime + .55f;
        }

        private void LateUpdate()
        {
            if (_world == null || !_world.IsCreated) return;
            var em = _world.EntityManager;
            int count=0;
            ulong lowest=ulong.MaxValue;
            int bestRank=-1, bestKills=-1;
            Entity primary=Entity.Null;
            var inspected = _selection.Inspection;
            bool hostile = inspected.Count > 0;
            bool changed = false, kept = false;
            // The deployment roster is sorted by UnitId. Do not reorder slots when choosing a primary.
            foreach (var e in _units)
            {
                if (!em.HasComponent<Combatant>(e)) continue;
                if (hostile)
                {
                    bool member = false;
                    for (int j=0; j<inspected.Count; j++)
                        if (inspected[j]==e) { member=true; break; }
                    if (!member) continue;
                }
                else if (!em.HasComponent<UnitSelected>(e) || !em.IsComponentEnabled<UnitSelected>(e)) continue;
                if (count == _members.Length) break;
                changed |= _members[count] != e;
                _members[count++] = e;
                kept |= e == _choice;
                ulong id=em.GetComponentData<UnitId>(e).Value;
                var candidate=em.GetComponentData<Combatant>(e);
                _ranks[count-1].Show(candidate.Rank);
                if (candidate.Rank < bestRank || (candidate.Rank == bestRank &&
                    (candidate.Kills < bestKills || (candidate.Kills == bestKills && id >= lowest)))) continue;
                bestRank=candidate.Rank;
                bestKills=candidate.Kills;
                primary=e;
                lowest=id;
            }
            for (int i=count; i<_lastCount; i++)
            {
                _members[i]=Entity.Null;
                _ranks[i].Show(0);
            }
            if (!kept) _choice = Entity.Null;
            if (Pulse != _choice || Time.unscaledTime >= PulseUntil) Pulse = Entity.Null;
            var mouse = Mouse.current;
            if (!PrototypeInputGate.MissionLocked && mouse != null && mouse.leftButton.wasPressedThisFrame)
            {
                Vector2 point = mouse.position.ReadValue();
                for (int i=0; i<count; i++)
                    if (RectTransformUtility.RectangleContainsScreenPoint(_frames[i].rectTransform,point))
                    {
                        Choose(i);
                        break;
                    }
            }
            if (_choice != Entity.Null) primary = _choice;
            bool active = em.HasComponent<Combatant>(primary);
            var c = active ? em.GetComponentData<Combatant>(primary) : default;
            var tint = !active ? Steel : c.Hostile ? Red : Green;
            if (changed || count != _lastCount || primary != _shown || _shownKills != c.Kills)
            {
                _shownKills=c.Kills;
                _rankLabel.text=active ? $"{Titles[c.Rank]}   /   {c.Kills} KILLS" : "";
                _primaryStars.Show(c.Rank);
                _lastCount=count;
                _shown=primary;
                _lastHealth=-1;
                _group.text=hostile ? "01    /    HOSTILE GROUP" : "01    /    FRIENDLY SQUAD";
                _count.color=hostile ? Red : Green;
                _count.text=hostile ? $"{count:00} / 08" : $"{count:00} / 12";
                for (int i=0; i<_slots.Length; i++)
                {
                    _frames[i].color=i<count && _members[i]==primary ? Gold : Ink;
                    _slots[i].color=i<count ? tint : Ink;
                    var unit = i<count ? em.GetComponentData<Combatant>(_members[i]) : default;
                    _slots[i].rectTransform.sizeDelta=unit.Titan ? new Vector2(21,20) : unit.Air ? new Vector2(8,21) : unit.Tank ? new Vector2(21,11) : new Vector2(13,13);
                    _slots[i].rectTransform.localRotation=Quaternion.Euler(0,0,unit.Air ? -28 : unit.Titan || unit.Melee || unit.Tank ? 0 : 45);
                }
                foreach (var mark in _portrait) mark.color=tint;
                _heading.text=!active ? "02    /    INSPECTOR" :
                    $"02    /    {(c.Hostile ? "HOSTILE" : "FRIENDLY")}    •    {em.GetComponentData<UnitId>(primary).Value:00}";
                _heading.color=_status.color=_bar.color=_accent.color=tint;
                _name.text=active ? (c.Titan ? "TITAN HEAVY WALKER" : c.Air ? "AERIAL GUNSHIP" : c.Tank ? "MISSILE TANK" : c.Melee ? "ASSAULT ROBOT" : "BEACON DRONE") : "NO UNIT SELECTED";
                _stats.text=active ? $"DAMAGE   {c.Damage}      /      RANGE   {c.Range:0.#} m      /      {(c.Titan ? "COOLDOWN" : "INTERVAL")}   {c.Interval:0.##} s" :
                    "Select a unit to inspect its systems";
                _action.text=hostile ? "LMB    /    Inspect unit" : count>0 ? "RMB    /    Ground     Move" : "LMB    /    Inspect unit";
                _alternate.color=hostile ? Red : Green;
                _alternate.text=hostile ? "HOSTILE    /    INSPECT ONLY" : count>0 ? "RMB    /    Hostile     Focus fire" : "DRAG   /   Select squad";
            }
            if (_lastHealth != c.Health)
            {
                _lastHealth=c.Health;
                _hp.text=active ? $"{c.Health} / {c.Maximum} HP" : "";
                _bar.rectTransform.sizeDelta=new Vector2(active ? 556f*c.Health/c.Maximum : 0,9);
            }
            var walker=c.Titan ? em.GetComponentData<TitanWalker>(primary) : default;
            string status=!active ? "" : c.Hostile ? "INSPECT ONLY" :
                walker.Charging!=Entity.Null ? "CHARGING" : walker.Moving ? "MARCHING" :
                walker.Blocked ? "PATH BLOCKED" :
                c.Air && em.GetComponentData<GunshipFlight>(primary).Blocked ? "AIR BLOCKED" :
                c.Focus != Entity.Null && c.FocusBlocked ? (c.Target != Entity.Null ? "FALLBACK" : "FOCUS BLOCKED") :
                c.Focus != Entity.Null ? (c.Target==c.Focus ? (c.Automatic ? "ENGAGING" : "FOCUS FIRE") : "APPROACHING") :
                c.FocusBlocked ? "FOCUS BLOCKED" : c.Target!=Entity.Null ? "ENGAGING" :
                c.Air ? (em.GetComponentData<GunshipFlight>(primary).Moving ? "FLYING" : "HOVER") :
                em.IsComponentEnabled<UnitMoveTarget>(primary) ? "MOVING" : "STANDBY";
            if (_status.text!=status) _status.text=status;
        }
    }
}
