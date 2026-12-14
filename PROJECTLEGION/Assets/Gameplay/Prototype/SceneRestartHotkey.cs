#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace ProjectLegion.Gameplay
{
    internal sealed class SceneRestartHotkey : MonoBehaviour
    {
        private const string Pending = "ProjectLegion.RestartPlayMode";
        private static AsyncOperation _reload;
        private static bool Busy => _reload is { isDone: false } || SessionState.GetBool(Pending, false);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Install()
        {
            if (Application.isBatchMode) return;
            var host = new GameObject("Scene Restart (R)") { hideFlags = HideFlags.HideInHierarchy };
            DontDestroyOnLoad(host);
            host.AddComponent<SceneRestartHotkey>();
        }

        private void Update()
        {
            var keyboard = Keyboard.current;
            if (keyboard == null || !keyboard.rKey.wasPressedThisFrame ||
                keyboard.ctrlKey.isPressed || keyboard.altKey.isPressed || keyboard.shiftKey.isPressed ||
                keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed ||
                EditorWindow.focusedWindow?.GetType().Name != "GameView" ||
                EditorGUIUtility.editingTextField || GUIUtility.keyboardControl != 0 ||
                (EventSystem.current && EventSystem.current.currentSelectedGameObject) || Busy) return;

            if (ReloadCurrent() == null) RestartPlayMode();
        }

        internal static AsyncOperation ReloadCurrent()
        {
            if (Busy) return _reload;
            var scene = SceneManager.GetActiveScene();
            // Only tested, standalone outpost scenes use Single. Preserve multi-scene setups.
            if (SceneManager.sceneCount != 1 || !scene.isLoaded || scene.path is not
                ("Assets/Game/Scenes/FrontierOutpost.unity" or
                 "Assets/Game/Scenes/FrontierOutpost_Showcase.unity" or
                 "Assets/Game/Scenes/FrontierOutpost_Combat.unity" or
                 "Assets/Game/Scenes/FrontierOutpost_Mission.unity" or
                 "Assets/Game/Scenes/FrontierOutpost_Titan.unity" or
                 "Assets/Game/Scenes/FrontierOutpost_AirSupport.unity" or
                 "Assets/Game/Scenes/FrontierOutpost_CombinedArms.unity" or
                 "Assets/Game/Scenes/FrontierOutpost_Mixed.unity")) return null;

            // Combat and Mixed are not in the build profile.
            _reload = EditorSceneManager.LoadSceneAsyncInPlayMode(scene.path,
                new LoadSceneParameters(LoadSceneMode.Single));
            return _reload;
        }

        [MenuItem("PROJECTLEGION/Restart Play Mode (Full)")]
        internal static void RestartPlayMode()
        {
            if (!EditorApplication.isPlaying || Busy) return;
            SessionState.SetBool(Pending, true);
            EditorApplication.ExitPlaymode();
        }

        [InitializeOnLoadMethod]
        private static void ListenForRestart()
        {
            EditorApplication.playModeStateChanged -= Resume;
            EditorApplication.playModeStateChanged += Resume;
        }

        private static void Resume(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.EnteredEditMode || !SessionState.GetBool(Pending, false)) return;
            SessionState.EraseBool(Pending);
            EditorApplication.delayCall += EditorApplication.EnterPlaymode;
        }
    }
}
#endif
