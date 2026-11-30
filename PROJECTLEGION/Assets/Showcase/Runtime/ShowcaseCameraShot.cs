using System;
using UnityEngine;

namespace ProjectLegion.Showcase
{
    public enum ShowcaseShotKind { Tracking, Crane, NavigationOverview }
    public enum ShowcaseTrackingSource { SceneTransform, SelectedUnits }

    [Serializable]
    public sealed class ShowcaseCameraShot
    {
        public ShowcaseShotKind Kind;
        [Tooltip("World-space camera pose at the start of the shot.")]
        public Transform Start;
        [Tooltip("World-space camera pose at the end of the shot.")]
        public Transform End;
        [Min(0.02f)] public float Duration = 6f;
        public bool EaseInOut = true;
        public ShowcaseTrackingSource TrackingSource;
        public Transform TrackingTarget;
    }
}
