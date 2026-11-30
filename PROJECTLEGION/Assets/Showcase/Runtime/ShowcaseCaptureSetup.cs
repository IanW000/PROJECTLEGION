using UnityEngine;

namespace ProjectLegion.Showcase
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(ShowcaseCameraDirector))]
    public sealed class ShowcaseCaptureSetup : MonoBehaviour
    {
        [SerializeField] private ShowcaseCapturePresets _presets;
        [Tooltip("Defaults to the tagged Main Camera.")]
        [SerializeField] private Camera _camera;
        [Tooltip("Optional world-space framing reference for Shot A. Sampled at the start of each take.")]
        [SerializeField] private Transform _massiveLookAtTarget;
        [SerializeField] private Transform _navigationLookAtTarget;

        private Transform _start, _end;

        [ContextMenu("A - Play Massive Scale")]
        public void PlayMassiveScale()
        {
            if (_presets != null) Play(_presets.MassiveScale, _massiveLookAtTarget);
        }

        [ContextMenu("B - Use Manual RTS Camera")]
        public void UseManualRtsCamera()
        {
            if (Application.isPlaying) GetComponent<ShowcaseCameraDirector>().Stop();
        }

        [ContextMenu("C - Play A Star Navigation Overview")]
        public void PlayNavigationOverview()
        {
            if (_presets != null) Play(_presets.Navigation, _navigationLookAtTarget);
        }

        private void OnDisable() => UseManualRtsCamera();

        private void Play(ShowcaseCapturePresets.Shot preset, Transform focusOverride)
        {
            if (!Application.isPlaying || !isActiveAndEnabled || preset == null) return;
            var camera = _camera != null ? _camera : Camera.main;
            if (camera == null) return;

            if (_start == null) _start = CreateAnchor("Capture Start");
            if (_end == null) _end = CreateAnchor("Capture End");
            var focus = focusOverride != null ? focusOverride.position : preset.Focus;
            SetPose(_start, preset.GetPose(focus, false));
            SetPose(_end, preset.GetPose(focus, true));
            GetComponent<ShowcaseCameraDirector>().PlayConfiguredShot(camera, new ShowcaseCameraShot
            {
                Kind = preset.Kind,
                Start = _start,
                End = _end,
                Duration = preset.Duration,
                EaseInOut = preset.EaseInOut
            }, preset.BlendSeconds);
        }

        private Transform CreateAnchor(string anchorName)
        {
            var anchor = new GameObject(anchorName).transform;
            anchor.SetParent(transform, false);
            return anchor;
        }

        private static void SetPose(Transform target, Pose pose) =>
            target.SetPositionAndRotation(pose.position, pose.rotation);
    }
}
