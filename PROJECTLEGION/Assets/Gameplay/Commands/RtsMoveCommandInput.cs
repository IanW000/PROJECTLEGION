using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;

namespace ProjectLegion.Gameplay
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Camera))]
    [DefaultExecutionOrder(110)]
    public sealed class RtsMoveCommandInput : MonoBehaviour
    {
        [SerializeField] private MeshFilter _ground;
        [SerializeField] private NavigationGridAuthoring _navigationGrid;
        [SerializeField] private bool _navigationEnabled;
        [SerializeField] private FormationNavigationHints _formationNavigation;
        [SerializeField, Min(RectangularFormation.MinimumSpacing)]
        private float _formationSpacing = RectangularFormation.DefaultSpacing;
        [SerializeField] private LocalAvoidanceSettings _localAvoidance = LocalAvoidanceSettings.Default;
        [SerializeField] private OverlapResolutionSettings _overlapResolution = OverlapResolutionSettings.Default;
        [SerializeField] private StuckDetectionSettings _stuckDetection = StuckDetectionSettings.Default;
        [SerializeField] private ArrivalManagementSettings _arrivalManagement = ArrivalManagementSettings.Default;
        private Camera _camera;
        private InputAction _move;
        private Vector2 _pointer;
        private bool _pending, _fromMap;
        private bool _avoidanceSettingsDirty = true;
        private World _configuredWorld;
        private bool _gridBuildAttempted;

        internal void ConfigureFormationHints(FormationNavigationHints hints) => _formationNavigation = hints;

        internal void CancelPending() => _pending = false;

        internal bool FeatureEnabled(int feature) => feature switch
        {
            0 => _localAvoidance.EnableLocalAvoidance,
            1 => _overlapResolution.EnableOverlapResolution,
            2 => _stuckDetection.EnableStuckDetection,
            3 => _arrivalManagement.EnableArrivalManagement,
            _ => _navigationEnabled
        };

        internal void SetFeature(int feature, bool enabled)
        {
            switch (feature)
            {
                case 0: _localAvoidance.EnableLocalAvoidance = enabled; break;
                case 1: _overlapResolution.EnableOverlapResolution = enabled; break;
                case 2: _stuckDetection.EnableStuckDetection = enabled; break;
                case 3: _arrivalManagement.EnableArrivalManagement = enabled; break;
                case 4:
                    _navigationEnabled = enabled;
                    _gridBuildAttempted = false;
                    break;
            }
            _avoidanceSettingsDirty = true;
        }

        private void OnValidate()
        {
            _avoidanceSettingsDirty = true;
            _gridBuildAttempted = false;
        }

        private void Awake()
        {
            _camera = GetComponent<Camera>();
            _move = new InputAction("Move selected units", InputActionType.Button, "<Mouse>/rightButton");
            _move.performed += OnMovePressed;
        }

        private void OnEnable()
        {
            _gridBuildAttempted = false;
            _move.Enable();
        }

        private void OnDisable()
        {
            _move.Disable();
            _pending = false;
            if (_configuredWorld is { IsCreated: true })
                _configuredWorld.GetExistingSystemManaged<UnitNavigationSystem>()?.Configure(false, null);
        }

        private void OnDestroy() => _move.Dispose();

        private void OnApplicationFocus(bool focused)
        {
            if (!focused)
                _pending = false;
        }

        private void OnMovePressed(InputAction.CallbackContext context)
        {
            if (!PrototypeInputGate.MissionLocked && Application.isFocused && Cursor.lockState != CursorLockMode.Locked &&
                context.control?.device is Mouse mouse)
            {
                _pointer = mouse.position.ReadValue();
                var map=PrototypeInputGate.Map;
                _fromMap=map && !map.Dragging && map.ContainsPoint(_pointer);
                _pending = _fromMap || (_camera.pixelRect.Contains(_pointer) && !PrototypeInputGate.PointerBlocked(_pointer));
            }
        }

        public event System.Action<Vector3> MoveSubmitted;

        private void LateUpdate()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world is { IsCreated: true } && world.GetExistingSystemManaged<UnitNavigationSystem>() is { } navigation)
            {
                ConfigureNavigation(navigation);
                world.GetExistingSystemManaged<UnitMoveCommandSystem>()?.ConfigureFormation(_formationNavigation);
            }
            if (world is { IsCreated: true } && (_avoidanceSettingsDirty || world != _configuredWorld) &&
                world.GetExistingSystemManaged<UnitMovementSystem>() is { } movement)
            {
                movement.ConfigureAvoidance(_localAvoidance);
                world.GetExistingSystemManaged<UnitOverlapResolutionSystem>()?.Configure(_overlapResolution);
                world.GetExistingSystemManaged<UnitStuckDetectionSystem>()?.Configure(_stuckDetection);
                world.GetExistingSystemManaged<UnitArrivalSystem>()?.Configure(_arrivalManagement);
                _configuredWorld = world;
                _avoidanceSettingsDirty = false;
            }

            if (!_pending)
                return;

            _pending = false;
            if (PrototypeInputGate.MissionLocked || !Application.isFocused || PrototypeInputGate.ResetPending ||
                (!_fromMap && PrototypeInputGate.PointerBlocked(_pointer)) || world is not { IsCreated: true } ||
                (_navigationEnabled && world.GetExistingSystemManaged<UnitNavigationSystem>() is not { GridReady: true }))
                return;

            if (_fromMap)
            {
                var map=PrototypeInputGate.Map;
                if (map && !map.Dragging && map.ContainsPoint(_pointer)) MoveFromMap(world,map.WorldXZ(_pointer));
                return;
            }

            Ray ray = _camera.ScreenPointToRay(_pointer);
            float maxDistance = (_camera.farClipPlane - _camera.nearClipPlane) /
                Vector3.Dot(ray.direction, _camera.transform.forward);
            var commands = world.GetExistingSystemManaged<UnitMoveCommandSystem>();
            if (commands != null && commands.CombatActive)
            {
                if (!commands.HasRecipients) return;
                var picked = world.GetOrCreateSystemManaged<UnitSelectionSystem>().Pick(ray, maxDistance);
                if (picked != Entity.Null)
                {
                    commands.Focus(picked, _formationSpacing);
                    return;
                }
            }
            if (TryGetGroundPoint(_ground, ray, maxDistance, out Vector3 destination))
            {
                Submit(world.GetExistingSystemManaged<UnitMoveCommandSystem>(), destination);
            }
        }

        internal void MoveFromMap(World world, Vector2 xz)
        {
            var commands=world.GetExistingSystemManaged<UnitMoveCommandSystem>();
            if (commands==null || !commands.CombatActive || !commands.HasRecipients || !_ground) return;
            // Same terrain/slope rejection and order path as a ground click. Never pick an enemy.
            var bounds=_ground.GetComponent<Renderer>().bounds;
            var ray=new Ray(new Vector3(xz.x,bounds.max.y+1,xz.y),Vector3.down);
            if (TryGetGroundPoint(_ground,ray,bounds.size.y+2,out var destination))
                Submit(commands,destination);
        }

        internal void Submit(UnitMoveCommandSystem commands, Vector3 destination)
        {
            if (commands == null) return;
            float spacing = _formationSpacing;
            if (_ground.TryGetComponent<BasinSurface>(out var surface))
                spacing = surface.Spacing(destination, spacing, _localAvoidance.CollisionRadius);
            commands.IssueMove((Unity.Mathematics.float3)destination, spacing);
            if (MoveSubmitted != null && commands.HasRecipients) MoveSubmitted(destination);
        }

        private void ConfigureNavigation(UnitNavigationSystem navigation)
        {
            if (!_navigationEnabled)
            {
                _gridBuildAttempted = false;
                navigation.Configure(false, null);
                return;
            }

            if (_navigationGrid != null && _navigationGrid.Grid is { AcceptsQueries: true })
                _gridBuildAttempted = false;
            else if (!_gridBuildAttempted)
            {
                _gridBuildAttempted = true;
                try
                {
                    if (_navigationGrid != null && _navigationGrid.isActiveAndEnabled)
                        _navigationGrid.Build();
                }
                catch (System.ArgumentException error) { Debug.LogWarning(error.Message, this); }
                catch (System.InvalidOperationException error) { Debug.LogWarning(error.Message, this); }
                if (_navigationGrid == null || _navigationGrid.Grid is not { AcceptsQueries: true })
                    Debug.LogWarning("Navigation grid unavailable. Check the grid reference and settings, then toggle Navigation off and on to retry.", this);
            }

            // Keep navigation commands blocked while the requested grid is unavailable.
            navigation.Configure(true, _navigationGrid != null ? _navigationGrid.Grid : null);
        }

        internal static bool TryGetGroundPoint(MeshFilter ground, Ray ray, float maxDistance, out Vector3 point)
        {
            point = default;
            if (ground == null || !ground.gameObject.activeInHierarchy || ground.sharedMesh == null)
                return false;

            if (ground.TryGetComponent<BasinSurface>(out var surface))
            {
                if (!surface.Ground || !surface.Ground.Raycast(ray, out var hit, maxDistance) ||
                    hit.normal.y < Mathf.Cos(30f * Mathf.Deg2Rad)) return false;
                point = hit.point;
                return true;
            }

            // Keep the transformed direction unnormalized so t remains a world-space ray distance.
            Matrix4x4 toLocal = ground.transform.worldToLocalMatrix;
            Vector3 origin = toLocal.MultiplyPoint3x4(ray.origin);
            Vector3 direction = toLocal.MultiplyVector(ray.direction);
            Bounds bounds = ground.sharedMesh.bounds;
            if (direction.y >= -0.00001f)
                return false;

            float distance = (bounds.center.y - origin.y) / direction.y;
            if (distance < 0f || distance > maxDistance)
                return false;

            Vector3 localPoint = origin + direction * distance;
            if (localPoint.x < bounds.min.x || localPoint.x > bounds.max.x ||
                localPoint.z < bounds.min.z || localPoint.z > bounds.max.z)
                return false;

            point = ray.GetPoint(distance);
            return true;
        }
    }
}
