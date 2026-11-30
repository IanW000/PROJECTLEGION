using System;
using UnityEngine;

namespace ProjectLegion.Showcase
{
    [CreateAssetMenu(menuName = "Project Legion/Showcase/Capture Presets")]
    public sealed class ShowcaseCapturePresets : ScriptableObject
    {
        [Serializable]
        public sealed class Shot
        {
            public ShowcaseShotKind Kind;
            [Tooltip("Reference position in world space. An optional scene target can override this position.")]
            public Vector3 Focus;
            public Vector3 StartFocusOffset;
            public Vector3 EndFocusOffset;
            public Vector3 StartCameraOffset;
            public Vector3 EndCameraOffset;
            [Min(0.02f)] public float Duration = 8f;
            [Min(0.02f)] public float BlendSeconds = 0.5f;
            public bool EaseInOut = true;

            public Pose GetPose(Vector3 focus, bool end)
            {
                var aim = focus + (end ? EndFocusOffset : StartFocusOffset);
                var offset = end ? EndCameraOffset : StartCameraOffset;
                return new Pose(aim + offset, offset.sqrMagnitude > 0.0001f
                    ? Quaternion.LookRotation(-offset, Vector3.up) : Quaternion.identity);
            }
        }

        public Shot MassiveScale = new Shot();
        [Tooltip("Framing reference and take length. Shot B uses the gameplay camera throughout.")]
        public Shot Interaction = new Shot();
        public Shot Navigation = new Shot();
    }
}
