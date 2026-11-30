using System;
using System.Collections.Generic;
using ProjectLegion.Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Showcase
{
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(100)]
    public sealed class ShowcaseCameraDirector : MonoBehaviour
    {
        private const int MaxSelectedUnits = 64;
        private const float SampleInterval = 0.1f;
        private static readonly HashSet<Camera> Owners = new HashSet<Camera>();

        [SerializeField] private Camera _camera;
        [SerializeField] private ShowcaseCameraShot[] _shots = Array.Empty<ShowcaseCameraShot>();
        [SerializeField, Min(0.02f)] private float _blendSeconds = 0.5f;
        [SerializeField, Min(0.01f)] private float _trackingResponse = 8f;

        private struct Shot
        {
            internal Pose Start, End;
            internal float Duration;
            internal bool Eased, TracksSelection, TracksTransform;
            internal Transform Target;
        }

        private Camera _ownedCamera;
        private RtsCameraController _previousController;
        private Pose _restoreLocal, _blendFrom;
        private Shot[] _playlist;
        private int _index;
        private float _shotTime, _blendTime, _sampleTime, _blendDuration;
        private Vector3 _origin, _latestCenter, _smoothedCenter;
        private World _trackingWorld;
        private Entity[] _trackedUnits;
        private bool _returning;

        public bool IsPlaying => _playlist != null;
        public int ShotIndex => IsPlaying && !_returning ? _index : -1;
        public string Status { get; private set; } = "Idle";

        internal void PlayConfiguredShot(Camera camera, ShowcaseCameraShot shot, float blendSeconds)
        {
            if (!Application.isPlaying || !isActiveAndEnabled) return;
            Stop();
            _camera = camera;
            _shots = new[] { shot };
            _blendSeconds = blendSeconds;
            Play();
        }

        [ContextMenu("Play or Restart Sequence")]
        public void Play()
        {
            if (!Application.isPlaying || !isActiveAndEnabled) return;
            Stop();
            if (_camera == null || !_camera.isActiveAndEnabled || _shots == null || _shots.Length == 0 ||
                !float.IsFinite(_blendSeconds) || !float.IsFinite(_trackingResponse))
            {
                Status = "Assign an active camera, a shot sequence and finite settings.";
                return;
            }

            var playlist = new Shot[_shots.Length];
            bool requiresSelection = false;
            for (int index = 0; index < _shots.Length; index++)
            {
                var source = _shots[index];
                if (source == null || source.Start == null || source.End == null ||
                    source.Duration <= 0f || !float.IsFinite(source.Duration))
                {
                    Status = $"Shot {index + 1} requires two poses and a positive duration.";
                    return;
                }
                bool tracks = source.Kind == ShowcaseShotKind.Tracking;
                bool selected = tracks && source.TrackingSource == ShowcaseTrackingSource.SelectedUnits;
                if (tracks && !selected && source.TrackingTarget == null)
                {
                    Status = $"Shot {index + 1} requires a tracking target.";
                    return;
                }
                requiresSelection |= selected;
                playlist[index] = new Shot
                {
                    Start = WorldPose(source.Start), End = WorldPose(source.End),
                    Duration = source.Duration, Eased = source.EaseInOut, Target = source.TrackingTarget,
                    TracksSelection = selected, TracksTransform = tracks && !selected
                };
            }
            if (requiresSelection && !CaptureSelection())
            {
                Status = $"Select 1 to {MaxSelectedUnits} units before starting.";
                return;
            }
            if (!Owners.Add(_camera))
            {
                ClearSelection();
                Status = "Another director already owns this camera.";
                return;
            }

            _ownedCamera = _camera;
            var cameraTransform = _camera.transform;
            _restoreLocal = new Pose(cameraTransform.localPosition, cameraTransform.localRotation);
            var controller = _camera.GetComponentInParent<RtsCameraController>();
            _previousController = controller != null && controller.enabled ? controller : null;
            if (_previousController != null) _previousController.enabled = false;
            _playlist = playlist;
            _index = 0;
            _blendDuration = Mathf.Max(0.02f, _blendSeconds);
            EnterShot();
        }

        [ContextMenu("Stop Sequence")]
        public void Stop()
        {
            if (IsPlaying) Release("Stopped");
        }

        private void LateUpdate() => Advance(Time.unscaledDeltaTime);
        private void OnDisable() => Stop();

        private void Advance(float delta)
        {
            if (!IsPlaying) return;
            if (_ownedCamera == null || _ownedCamera != _camera || !_ownedCamera.isActiveAndEnabled)
            {
                Release("Camera lost or changed.");
                return;
            }

            // Consume any remaining time across phase boundaries so shot timing is independent of frame rate.
            while (delta > 0f && IsPlaying)
            {
                if (_returning)
                {
                    _blendTime += delta;
                    ApplyBlend(RestoreWorldPose());
                    if (_blendTime >= _blendDuration) Release("Complete");
                    return;
                }

                var shot = _playlist[_index];
                bool blending = _blendTime < _blendDuration;
                float step = Mathf.Min(delta, blending ? _blendDuration - _blendTime : shot.Duration - _shotTime);
                if (!UpdateCenter(shot, step))
                {
                    Release("Tracking target lost.");
                    return;
                }
                if (blending)
                {
                    _blendTime += step;
                    ApplyBlend(Offset(shot.Start));
                }
                else
                {
                    _shotTime += step;
                    float fraction = Mathf.Clamp01(_shotTime / shot.Duration);
                    Apply(Offset(Interpolate(shot.Start, shot.End, shot.Eased ? Ease(fraction) : fraction)));
                    if (_shotTime >= shot.Duration)
                    {
                        if (++_index == _playlist.Length)
                        {
                            _returning = true;
                            BeginBlend();
                            Status = "Returning to gameplay camera";
                        }
                        else EnterShot();
                    }
                }
                delta -= step;
            }
        }

        private void EnterShot()
        {
            _shotTime = _sampleTime = 0f;
            if (!TryCenter(_playlist[_index], out _origin))
            {
                Release("Tracking target lost.");
                return;
            }
            _latestCenter = _smoothedCenter = _origin;
            BeginBlend();
            Status = $"Shot {_index + 1}/{_playlist.Length}";
        }

        private void BeginBlend()
        {
            _blendFrom = WorldPose(_ownedCamera.transform);
            _blendTime = 0f;
        }

        private bool UpdateCenter(Shot shot, float delta)
        {
            if (shot.TracksTransform && shot.Target == null) return false;
            if (shot.TracksSelection && (_trackingWorld == null || !_trackingWorld.IsCreated)) return false;
            _sampleTime += delta;
            if (!shot.TracksSelection || _sampleTime >= SampleInterval)
            {
                if (!TryCenter(shot, out _latestCenter)) return false;
                _sampleTime %= SampleInterval;
            }
            _smoothedCenter = Vector3.Lerp(_smoothedCenter, _latestCenter,
                1f - Mathf.Exp(-Mathf.Max(0.01f, _trackingResponse) * delta));
            return true;
        }

        private bool CaptureSelection()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated) return false;
            using var query = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<UnitTag>(), ComponentType.ReadOnly<UnitSelected>(),
                ComponentType.ReadOnly<LocalToWorld>());
            int count = query.CalculateEntityCount();
            if (count == 0 || count > MaxSelectedUnits) return false;
            using var selected = query.ToEntityArray(Allocator.Temp);
            _trackedUnits = selected.ToArray();
            _trackingWorld = world;
            return true;
        }

        private bool TryCenter(Shot shot, out Vector3 center)
        {
            center = Vector3.zero;
            if (shot.TracksTransform)
            {
                if (shot.Target == null) return false;
                center = shot.Target.position;
            }
            if (!shot.TracksSelection) return true;
            if (_trackingWorld == null || !_trackingWorld.IsCreated || _trackedUnits == null) return false;
            var manager = _trackingWorld.EntityManager;
            foreach (var entity in _trackedUnits)
            {
                if (!manager.HasComponent<LocalToWorld>(entity)) return false;
                var position = manager.GetComponentData<LocalToWorld>(entity).Position;
                center += new Vector3(position.x, position.y, position.z);
            }
            center /= _trackedUnits.Length;
            return true;
        }

        private void ClearSelection()
        {
            _trackingWorld = null;
            _trackedUnits = null;
        }

        private void Release(string status)
        {
            var camera = _ownedCamera;
            var controller = _previousController;
            _ownedCamera = null;
            _previousController = null;
            _playlist = null;
            _returning = false;
            ClearSelection();
            Owners.Remove(camera);
            if (camera != null)
            {
                camera.transform.SetLocalPositionAndRotation(_restoreLocal.position, _restoreLocal.rotation);
                if (controller != null) controller.enabled = true;
            }
            Status = status;
        }

        private Pose RestoreWorldPose()
        {
            var parent = _ownedCamera.transform.parent;
            return parent == null ? _restoreLocal : new Pose(parent.TransformPoint(_restoreLocal.position),
                parent.rotation * _restoreLocal.rotation);
        }

        private Pose Offset(Pose pose) => new Pose(pose.position + _smoothedCenter - _origin, pose.rotation);
        private void ApplyBlend(Pose goal) => Apply(Interpolate(_blendFrom, goal, Ease(Mathf.Clamp01(_blendTime / _blendDuration))));
        private void Apply(Pose pose) => _ownedCamera.transform.SetPositionAndRotation(pose.position, pose.rotation);
        private static Pose WorldPose(Transform target) => new Pose(target.position, target.rotation);
        private static float Ease(float t) => t * t * (3f - 2f * t);
        private static Pose Interpolate(Pose from, Pose to, float t) =>
            new Pose(Vector3.Lerp(from.position, to.position, t), Quaternion.Slerp(from.rotation, to.rotation, t));
    }
}
