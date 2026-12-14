using ProjectLegion.Gameplay;
using Unity.Entities;
using UnityEditor;
using UnityEngine;

namespace ProjectLegion.Showcase.Editor
{
    // Transient Play Mode data only. No rank overrides are serialized on the scene.
    internal sealed class VeterancyPreview : EditorWindow
    {
        private int _kills;

        [MenuItem("PROJECTLEGION/Combat/Veterancy preview (Play Mode)")]
        private static void Open() => GetWindow<VeterancyPreview>("Veterancy test");

        private void OnGUI()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            var hud = FindFirstObjectByType<CombatHud>();
            var battle = FindFirstObjectByType<DroneEncounter>();
            if (!EditorApplication.isPlaying || !hud || !battle || world == null || !world.IsCreated ||
                !world.EntityManager.HasComponent<Combatant>(hud.Primary))
            {
                EditorGUILayout.HelpBox("Play the combat scene and select or inspect a unit.",MessageType.Info);
                return;
            }
            var em = world.EntityManager;
            var ranks = em.GetComponentData<DroneRanks>(battle.Stream);
            var unit = em.GetComponentData<Combatant>(hud.Primary);
            if (unit.Titan) ranks = em.GetComponentData<TitanStats>(battle.Stream).Ranks;
            if (unit.Air) ranks = em.GetComponentData<AirStats>(battle.Stream).Ranks;
            if (unit.Tank) ranks = em.GetComponentData<TankStats>(battle.Stream).Ranks;
            if (unit.Melee) ranks = em.GetComponentData<AssaultRanks>(battle.Stream).Table;
            GUILayout.Label($"HUD primary #{em.GetComponentData<UnitId>(hud.Primary).Value}   /   Play Mode only");
            GUILayout.BeginHorizontal();
            for (byte i=0;i<4;i++)
                if (GUILayout.Button($"Rank {i}")) _kills = ranks.Stats(i).kills;
            GUILayout.EndHorizontal();
            _kills = Mathf.Clamp(EditorGUILayout.IntField("Starting kills",_kills),0,9999);
            if (GUILayout.Button($"Apply rank {ranks.For(_kills)} to HUD primary"))
            {
                ranks.Apply(ref unit,_kills,0);
                unit.PromotedAt=0;
                em.SetComponentData(hud.Primary,unit);
            }
        }

        private void OnInspectorUpdate() => Repaint();
    }
}
