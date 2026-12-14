using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using static ProjectLegion.Gameplay.CombatHud;

namespace ProjectLegion.Gameplay
{
    internal sealed class MissionHud : MonoBehaviour
    {
        private static readonly Color Ink=new Color32(11,20,29,249);
        private static readonly Color Steel=new Color32(158,187,204,255);
        private static readonly Color Green=new Color32(112,255,135,255);
        private static readonly Color Gold=new Color32(255,205,78,255);
        private static readonly Color Red=new Color32(255,104,81,255);
        private World _world;
        private Entity _stream;
        private Font _font;
        private RectTransform _shade, _card;
        private Image _stripe, _action;
        private Text _title, _detail, _button, _remaining;
        private Color _accent=Green;
        private bool _pressed, _reloading;
        private int _second=-1, _friends=-1, _enemies=-1;
        internal RectTransform Tracker { get; private set; }
        internal bool Modal { get; private set; } = true;

        private Text Label(RectTransform parent, float x, float y, float width, float height,
            int size, Color tint, string value)
        {
            var label=Place(parent,"Text",x,y,width,height).gameObject.AddComponent<Text>();
            label.raycastTarget=false;
            label.font=_font;
            label.fontSize=size;
            label.color=tint;
            label.alignment=TextAnchor.MiddleLeft;
            label.text=value;
            return label;
        }

        private void Awake()
        {
            PrototypeInputGate.Mission=this;
            _font=Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            var root=new GameObject("Kestrel mission",typeof(RectTransform),typeof(Canvas),typeof(CanvasScaler));
            root.transform.SetParent(transform,false);
            var canvas=root.GetComponent<Canvas>();
            canvas.renderMode=RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder=60;
            var scaler=root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode=CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution=new Vector2(1600,900);
            scaler.screenMatchMode=CanvasScaler.ScreenMatchMode.Expand;

            Tracker=Strip(root.transform,20,-96,426,76,Ink).rectTransform;
            Tracker.anchorMin=Tracker.anchorMax=Vector2.up;
            Strip(Tracker,0,0,4,76,Green);
            Label(Tracker,18,38,400,30,16,Steel,"OBJECTIVE    /    ELIMINATE HOSTILE FORCES");
            _remaining=Label(Tracker,18,6,400,35,20,Color.white,"");
            Tracker.gameObject.SetActive(false);

            _shade=Strip(root.transform,0,0,0,0,new Color32(4,10,17,163)).rectTransform;
            _shade.anchorMax=Vector2.one;
            _card=Strip(_shade,-360,-209,720,418,Ink).rectTransform;
            _card.anchorMin=_card.anchorMax=Vector2.one*.5f;
            _stripe=Strip(_card,0,413,720,5,Green);
            Label(_card,38,353,650,32,19,Steel,"Operation: Kestrel Breakthrough");
            _title=Label(_card,36,285,650,64,42,Green,"MISSION BRIEFING");
            Strip(_card,38,270,644,1,new Color32(62,83,99,255));
            _detail=Label(_card,38,118,650,143,21,Color.white,
                "Eliminate all hostile combat units.\nLose your entire force and the mission fails.\n\nCommand drones, assault robots, missile tanks,\ngunships and a Titan heavy walker.");
            _action=Strip(_card,38,37,310,58,Steel);
            _button=Label(_action.rectTransform,0,0,310,58,19,Ink,"DEPLOYING...");
            _button.alignment=TextAnchor.MiddleCenter;
            _button.fontStyle=FontStyle.Bold;
        }

        internal void Deploy(World world, Entity stream, Entity[] units)
        {
            _world=world;
            _stream=stream;
            MissionProgress.Prepare(world.EntityManager,stream,units);
            _button.text="START MISSION   >";
        }

        internal bool StartMission()
        {
            if (_world==null || !_world.IsCreated || !_world.EntityManager.HasComponent<MissionProgress>(_stream))
                return false;
            var em=_world.EntityManager;
            var match=em.GetComponentData<MissionProgress>(_stream);
            if (!match.Begin(_world.Time.ElapsedTime)) return false;
            em.SetComponentData(_stream,match);
            Modal=false;
            _shade.gameObject.SetActive(false);
            Tracker.gameObject.SetActive(true);
            ShowProgress(match);
            return true;
        }

        private static string Clock(int seconds) => $"{seconds/60:00}:{seconds%60:00}";

        private void ShowProgress(MissionProgress m)
        {
            int seconds=(int)m.Duration;
            if (_second==seconds && _friends==m.Friends && _enemies==m.Enemies) return;
            _second=seconds;
            _friends=m.Friends;
            _enemies=m.Enemies;
            _remaining.text=$"HOSTILES  {m.Enemies}/{m.InitialEnemies}     ALLIES  {m.Friends}/{m.InitialFriends}     {Clock(seconds)}";
        }

        private void ShowResult(MissionProgress m)
        {
            Modal=true;
            Tracker.gameObject.SetActive(false);
            _shade.gameObject.SetActive(true);
            bool won=m.Phase==MissionPhase.Victory;
            _accent=won ? Gold : Red;
            _stripe.color=_title.color=_accent;
            _title.text=won ? "VICTORY" : "DEFEAT";
            _detail.text=$"Mission duration     {Clock((int)m.Duration)}\n"+
                $"Hostiles eliminated     {m.InitialEnemies-m.Enemies} / {m.InitialEnemies}\n"+
                $"Friendly units lost     {m.InitialFriends-m.Friends}\n"+
                $"Friendly survivors     {m.Friends} / {m.InitialFriends}";
            _button.text="RESTART MISSION   >";
#if !UNITY_EDITOR
            if (SceneManager.GetActiveScene().buildIndex<0)
            {
                _button.text="SCENE NOT IN BUILD";
                _action.color=Steel;
                _reloading=true;
            }
#endif
        }

        internal AsyncOperation RestartMission()
        {
            if (_reloading) return null;
#if UNITY_EDITOR
            var reload=SceneRestartHotkey.ReloadCurrent();
            if (reload==null) SceneRestartHotkey.RestartPlayMode();
#else
            int index=SceneManager.GetActiveScene().buildIndex;
            if (index<0) return null;
            var reload=SceneManager.LoadSceneAsync(index,LoadSceneMode.Single);
#endif
            _reloading=true;
            return reload;
        }

        private void LateUpdate()
        {
            if (_reloading || _world==null || !_world.IsCreated ||
                !_world.EntityManager.HasComponent<MissionProgress>(_stream)) return;
            var match=_world.EntityManager.GetComponentData<MissionProgress>(_stream);
            if (match.Phase==MissionPhase.Active) { ShowProgress(match); return; }
            if (!Modal) ShowResult(match);
            var mouse=Mouse.current;
            if (_reloading || !Application.isFocused || mouse==null) { _pressed=false; return; }
            bool over=RectTransformUtility.RectangleContainsScreenPoint(_action.rectTransform,mouse.position.ReadValue());
            if (mouse.leftButton.wasPressedThisFrame) _pressed=over;
            _action.color=over ? Color.Lerp(_accent,_pressed ? Color.black : Color.white,.22f) : _accent;
            if (!mouse.leftButton.wasReleasedThisFrame) return;
            bool activate=_pressed && over;
            _pressed=false;
            if (!activate) return;
            if (match.Phase==MissionPhase.Briefing) StartMission();
            else RestartMission();
        }

        private void OnDestroy()
        {
            if (PrototypeInputGate.Mission==this) PrototypeInputGate.Mission=null;
        }
    }
}
