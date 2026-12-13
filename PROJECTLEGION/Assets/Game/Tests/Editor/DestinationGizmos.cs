using ProjectLegion.Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;

namespace ProjectLegion.Frontier.Tests
{
    [InitializeOnLoad]
    internal static class DestinationGizmos
    {
        private const string Menu = "PROJECTLEGION/Frontier Outpost/Show move destinations";
        private static bool _show;

        static DestinationGizmos() => SceneView.duringSceneGui += Draw;

        [MenuItem(Menu)]
        private static void Toggle()
        {
            _show = !_show;
            UnityEditor.Menu.SetChecked(Menu, _show);
            SceneView.RepaintAll();
        }

        private static void Draw(SceneView view)
        {
            if (!_show || !Application.isPlaying || Event.current.type != EventType.Repaint) return;
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated) return;
            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(typeof(UnitSelected), typeof(SquadNavigation),
                typeof(UnitNavigationState), typeof(LocalTransform), typeof(UnitMovementProgress));
            using var units = query.ToEntityArray(Allocator.Temp);
            using var scope = new Handles.DrawingScope(Color.white);
            foreach (var e in units)
            {
                var n = em.GetComponentData<UnitNavigationState>(e);
                if (n.Command == 0) continue;
                Vector3 click = n.CommandClick;
                Vector3 preferred = new Vector3(n.PreferredSlot.x, .12f, n.PreferredSlot.y);
                Vector3 actual = new Vector3(n.Destination.x, .14f, n.Destination.y);
                Handles.color = Color.yellow;
                Handles.DrawWireDisc(click + Vector3.up * .1f, Vector3.up, .45f);
                Handles.color = n.Failed || n.Assignment != DestinationKind.Preferred ? Color.red : Color.white;
                Handles.DrawWireDisc(preferred, Vector3.up, .25f);
                if (!n.Failed)
                {
                    Handles.color = Color.green;
                    Handles.DrawWireDisc(actual, Vector3.up, .34f);
                    Handles.DrawDottedLine(preferred, actual, 4);
                }
                if (n.Failed || em.GetComponentData<UnitMovementProgress>(e).State == UnitMovementState.Waiting)
                {
                    Vector3 p = em.GetComponentData<LocalTransform>(e).Position;
                    Handles.Label(p + Vector3.up, n.Failed ? $"{n.Assignment}/{n.Status}" : "Waiting");
                }
            }
        }
    }
}