using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Rendering;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace ProjectLegion.Gameplay
{
    public sealed class GameplayBenchmarkRunner : MonoBehaviour
    {
        [SerializeField] private GameObject _wall;
        [SerializeField] private string _buildOptions;
        [SerializeField] private string _scriptingBackend;
        [SerializeField] private string _profile = "Legacy";
        private World _world;
        private SimulationSystemGroup _group;
        private IRateManager _priorRate;
        private UnitNavigationSystem _navigation;
        private UnitMoveCommandSystem _commands;
        private UnitNavigationRecoverySystem _recovery;
        private NavigationGrid _grid;
        private GameplayBenchmarkCapture _capture;
        private readonly Stopwatch _clock = new Stopwatch();
        private Entity[] _units;
        private UnitSample[] _samples;
        private NavigationSample[] _nav;
        private float2[] _positions;
        private ulong[] _unitIds;
        private CommandSample[] _commandSamples;
        private int[] _expectedCommands;
        private readonly HashSet<int2> _publishedGoalCells = new HashSet<int2>();
        private BenchmarkSeparation _separation;
        private bool _capacity, _small, _batched;
        private bool _k1;
        private readonly AdmissionGate _admission = new AdmissionGate();
        private SafetySample[] _safety;
        private int _safetyCount;
        private double _backlogSince = -1;
        private int _groupSize, _commandsIssued, _commandAtStep = -1;

        internal enum AdmissionPhase { None, WorldReady, Spawn, Geometry, Output, Capacity, Render, Passed, Dispatched }

        internal sealed class AdmissionGate
        {
            internal AdmissionPhase Phase { get; private set; }

            internal void Advance(AdmissionPhase next, bool valid, string evidence)
            {
                if ((int)next != (int)Phase + 1 || !valid)
                    throw new InvalidOperationException($"K1 admission {next} rejected: {evidence}");
                Phase = next;
            }

            internal static bool IdlePool(UnitNavigationSystem.CapacitySnapshot value) =>
                value.Step > 0 && value.Owners == 0 && value.FreeSlots == 128 &&
                value.Reservations == 0 && value.Queued == 0 && value.Running == 0 && value.ReadyBeforeConsumption == 0;

            // The generated capacity scene has only dark background and ground aside from the mint ECS units.
            internal static int UnitPixels(Color32[] pixels)
            {
                int count = 0;
                foreach (Color32 p in pixels)
                    if (p.g > 150 && p.g > p.r + 45 && p.b > 90) count++;
                return count;
            }

            internal static void ProbeOutput(string directory)
            {
                Directory.CreateDirectory(directory);
                using var stream = new FileStream(Path.Combine(directory, "admission-probe.txt"), FileMode.CreateNew);
                stream.WriteByte(1);
                stream.Flush(true);
            }
        }

        private struct SafetySample
        {
            internal BenchmarkSeparation.Sample Pairs;
            internal int Step, Units, Invalid;
            internal double Milliseconds;
            internal float2 FirstPosition, SecondPosition;
        }

        [Serializable]
        private sealed class AdmissionEvidence
        {
            public string phase;
            public int units, snapshotStep, owners, freeSlots, reservations, unitPixels;
            public float minimumSeparation;
        }
        private RunSummary _summary;
        private RecoveryEventBuffer _recoveryEvents;
        private bool _observe;

        internal struct RecoverySample
        {
            internal UnitNavigationRecoverySystem.RecoveryEvent Event;
            internal int Step, Frame;
            internal double WallSeconds;
        }

        internal sealed class RecoveryEventBuffer
        {
            internal readonly RecoverySample[] Samples;
            internal int Count { get; private set; }
            internal int Dropped { get; private set; }

            internal RecoveryEventBuffer(int capacity) => Samples = new RecoverySample[capacity];

            internal void Add(RecoverySample sample)
            {
                if (Count == Samples.Length)
                {
                    Dropped++;
                    return;
                }
                Samples[Count++] = sample;
            }
        }

        private void RecordRecovery(UnitNavigationRecoverySystem.RecoveryEvent entry)
        {
            if (_step < 0 || _step >= _measurement) return;
            _recoveryEvents.Add(new RecoverySample
            {
                Event = entry, Step = _step, Frame = Time.frameCount, WallSeconds = _clock.Elapsed.TotalSeconds
            });
        }
        private string _output;
        private string _error;
        private RecaptureRun _recapture;
        private bool _diagnostic, _wallCase, _running, _screenshot;
        private int _step, _warmup, _measurement, _frameSteps, _navCount;
        private double _lastFrame;

        [Serializable]
        internal sealed class RunSummary
        {
            public string scenario, unity, buildOptions, scriptingBackend, burstAot, graphicsApi, gpu, cpu, quality, systemOrder;
            public int schemaVersion = 2;
            public int schemaRevision;
            public string measurementVersion = "8.10-M2-B1";
            public string gitCommit, buildSignature, scenarioSignature, samplingMode;
            public string detourExecuted = "NA";
            public int recoveryEventCapacity, recoveryEventDropped, recoveryEventCount;
            public string initialization = "scene_and_baked_units_ready_before_warmup";
            public string gpuCounter = "NA_if_unavailable", schedulerQueueLatency = "NA";
            public string workerJobCosts = "NA", spatialSteeringMovementOverlapCosts = "NA", navigationNativeTotal = "NA";
            public string safetySampling, result, realtimeSimulation;
            public string formationSlotValidation, safetyCoverage;
            public int commandsIssued, selectedUnitsTotal, commandedUnitsTotal, safetyEndpointSteps, movedUnits;
            public float separationQueryRadius;
            public float initialMinimumSeparation = -1;
            public string admissionPhase, abortReason, dataIntegrity;
            public int admissionPixels, lastValidStep = -1, frameBufferCapacity = GameplayBenchmarkCapture.FrameCapacity;
            public int admissionSnapshotStep, admissionOwners, admissionFreeSlots, admissionReservations;
            public double peakSimulationBacklogSeconds, realtimeSimulationFactor;
            public bool development, diagnostic, frameBufferFull;
            public int width, height, units, renderableEntities, visibleRenderBounds, warmupSteps, measurementSteps, commandStep, frameSamples;
            public int original, alternative, incomplete, firstCompletionStep = -1, allCompletedStep = -1;
            public int submitted, routeHighWater = -1, saturatedSteps = -1, capacityExceeded, f2Searches;
            public float fixedDeltaSeconds, minPostOverlapSeparation = -1;
            public int illegalGeometryCrossings = -1;
            public double measurementWallSeconds, medianMs, p95Ms, p99Ms;
        }

        private struct NavigationSample
        {
            public int Step, Frame, Submitted, Pending, Waiting, Owners, Capacity, PoolBytes;
            public UnitNavigationSystem.CapacitySnapshot Observation;
            public int F2Started, F2Found, F2Discarded, F2NoReattach, F2Budget, F2QueueFull, F2QueuePeak;
            public long F2Failed, F2Accepted, F2Reattached;
            public double Seconds, UpdateMs, LastRequestResultMs;
        }

        private struct UnitSample
        {
            public int ArrivalStep, LongestIdle, Idle;
            public float Best;
            public float2 Position, OriginalSlot;
            public UnitNavigationState Navigation;
            public UnitArrivalState Arrival;
            public uint CommandVersion;
        }

        private struct CommandSample
        {
            internal int Step, Frame, Group, Selected, Commanded;
            internal double Seconds;
            internal float2 Click;
        }

        private IEnumerator Start()
        {
            string[] args = Environment.GetCommandLineArgs();
            string scenario = Value(args, "-rts-benchmark");
            _output = Value(args, "-rts-output");
            if (_profile == "RecaptureLauncher")
            {
                string profile = GameplayBenchmarkInput.RecaptureProfile(scenario);
                if (profile == null || _output == null)
                    Fail("Use -rts-benchmark R1|R2|R3|R4OFF|R4ON -rts-output <new directory>.");
                else
                    SceneManager.LoadScene($"Assets/Benchmarks/Gameplay/Generated/{profile}/GameplayBenchmark.unity");
                yield break;
            }
            if (_profile.StartsWith("Recapture", StringComparison.Ordinal))
            {
                yield return StartRecapture(scenario);
                yield break;
            }
            if (scenario == null || _output == null)
            {
                Fail("Use -rts-benchmark A|B|C|K1|K2|Small -rts-output <directory>.");
                yield break;
            }
            if (!GameplayBenchmarkInput.TryScenario(_profile, scenario, out int count))
            {
                Fail($"Scenario {scenario} does not match baked profile {_profile}.");
                yield break;
            }
            if (Directory.Exists(_output) && (File.Exists(Path.Combine(_output, "run.json")) ||
                File.Exists(Path.Combine(_output, "navigation.csv"))))
            {
                Fail("Benchmark output already contains measurement data.");
                yield break;
            }
            bool smoke = Array.IndexOf(args, "-rts-smoke") >= 0;
            _k1 = scenario == "K1";
            _capacity = _profile != "Legacy";
            _small = _profile == "Small";
            _batched = scenario is "K2" or "Small";
            _diagnostic = Array.IndexOf(args, "-rts-diagnostic") >= 0;
            if (_k1 && (smoke || !_diagnostic))
            {
                Fail("K1 admission requires the full-window Diagnostic profile.");
                yield break;
            }
            _observe = _diagnostic || Array.IndexOf(args, "-rts-observation-off") < 0;
            _screenshot = smoke || _capacity;
            _wallCase = scenario == "C";
            _warmup = _small || smoke ? 12 : GameplayBenchmarkInput.Warmup;
            _measurement = _small ? 600 : scenario == "K2" ? 1650 : smoke ? 90 : GameplayBenchmarkInput.Measurement;
            _units = new Entity[count];
            _samples = new UnitSample[count];
            _positions = new float2[count];
            _unitIds = new ulong[count];
            _nav = new NavigationSample[_measurement];
            if (_k1) _safety = new SafetySample[_measurement];
            if (_capacity)
            {
                _groupSize = GameplayBenchmarkInput.CapacitySpawnSize(_small);
                _expectedCommands = new int[count];
                _commandSamples = new CommandSample[_batched ? count / _groupSize : 1];
            }
            QualitySettings.SetQualityLevel(Array.IndexOf(QualitySettings.names, "PC"), true);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.runInBackground = true;
            Screen.SetResolution(1920, 1080, FullScreenMode.Windowed);
            if (_wall != null) _wall.SetActive(_wallCase);
            yield return null;
            _world = World.DefaultGameObjectInjectionWorld;
            if (_world == null)
            {
                Fail("Default ECS world unavailable.");
                yield break;
            }
            using var query = _world.EntityManager.CreateEntityQuery(typeof(PrototypeUnit), typeof(LocalTransform));
            double deadline = _k1 ? 60 : Time.realtimeSinceStartupAsDouble + 30;
            while (query.CalculateEntityCount() != count && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            try
            {
                Initialize(query, scenario);
                if (_k1) StartCoroutine(ValidateAdmissionFrame());
            }
            catch (Exception exception)
            {
                Fail($"Initialization at {_admission.Phase}: {exception}");
            }
        }

        private void Initialize(EntityQuery query, string scenario)
        {
            _world.EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            using var entities = query.ToEntityArray(Allocator.Temp);
            if (entities.Length != _units.Length) throw new InvalidOperationException("Baked spawn count does not match the profile.");
            _group = _world.GetExistingSystemManaged<SimulationSystemGroup>();
            _commands = _world.GetExistingSystemManaged<UnitMoveCommandSystem>();
            _navigation = _world.GetExistingSystemManaged<UnitNavigationSystem>();
            _recovery = _world.GetExistingSystemManaged<UnitNavigationRecoverySystem>();
            _commands.ConfigureFormation(default);
            _navigation.ConfigureFlowBackend(false);
            _recovery.FinalApproachEnabled = false;
            _grid = _capacity ? GameplayBenchmarkInput.CreateCapacityGrid() : GameplayBenchmarkInput.CreateGrid(_wallCase);
            if (!_capacity) GameplayBenchmarkInput.Validate(_grid);
            if (_capacity && _diagnostic) _separation = new BenchmarkSeparation(_grid.Size, _units.Length);
            _navigation.Configure(scenario != "A", scenario == "A" ? null : _grid);
            _summary = new RunSummary
            {
                scenario = scenario, unity = Application.unityVersion, buildOptions = _buildOptions,
                scriptingBackend = _scriptingBackend, burstAot = "see build log",
                graphicsApi = SystemInfo.graphicsDeviceType.ToString(), gpu = SystemInfo.graphicsDeviceName, cpu = SystemInfo.processorType,
                quality = QualitySettings.names[QualitySettings.GetQualityLevel()], width = Screen.width, height = Screen.height,
                development = Debug.isDebugBuild, diagnostic = _diagnostic, units = entities.Length,
                warmupSteps = _warmup, measurementSteps = _measurement, fixedDeltaSeconds = GameplayBenchmarkInput.Delta,
                safetySampling = _diagnostic ? "post-Overlap endpoint separation and swept center vs static wall" : "NA"
            };
            var manager = _world.EntityManager;
            var cameraPlanes = GeometryUtility.CalculateFrustumPlanes(Camera.main);
            var seenIds = new HashSet<ulong>();
            foreach (Entity entity in entities)
            {
                ulong unitId = manager.GetComponentData<UnitId>(entity).Value;
                float2 spawn = manager.GetComponentData<LocalTransform>(entity).Position.xz;
                int index = _capacity ? GameplayBenchmarkInput.CapacitySpawnIndex(spawn, _small) : checked((int)unitId - 1);
                if (unitId == 0 || !seenIds.Add(unitId) || (uint)index >= (uint)_units.Length || _units[index] != Entity.Null ||
                    (_k1 && (!_grid.TryWorldToCell(spawn, out var cell) || !_grid.AsReadOnly().IsWalkable(cell))) ||
                    (!_capacity && math.distance(spawn, GameplayBenchmarkInput.Start(index)) > .001f))
                    throw new InvalidOperationException("Baked spawn does not match the fixed benchmark input.");
                _units[index] = entity;
                _unitIds[index] = unitId;
                _positions[index] = spawn;
                _samples[index].ArrivalStep = -1;
                _samples[index].Best = float.PositiveInfinity;
                if (manager.HasComponent<MaterialMeshInfo>(entity) && manager.HasComponent<WorldRenderBounds>(entity))
                {
                    _summary.renderableEntities++;
                    var bounds = manager.GetComponentData<WorldRenderBounds>(entity).Value;
                    if (GeometryUtility.TestPlanesAABB(cameraPlanes, new Bounds(bounds.Center, bounds.Extents * 2)))
                        _summary.visibleRenderBounds++;
                }
            }
            if (_summary.renderableEntities != _units.Length || _summary.visibleRenderBounds == 0)
                throw new InvalidOperationException("Entities Graphics render components or camera coverage missing.");

            _summary.systemOrder = VerifySystemChain();
            var presentation = _world.GetExistingSystemManaged<PresentationSystemGroup>();
            var graphics = _world.GetExistingSystemManaged<EntitiesGraphicsSystem>();
            if (presentation == null || !presentation.Enabled || graphics == null || !graphics.Enabled)
                throw new InvalidOperationException("Entities Graphics presentation is not active.");
            _summary.systemOrder += " | Presentation: " + nameof(EntitiesGraphicsSystem);
            if (_k1)
            {
                _admission.Advance(AdmissionPhase.WorldReady, Time.realtimeSinceStartupAsDouble < 60, "startup deadline");
                _admission.Advance(AdmissionPhase.Spawn, seenIds.Count == 1000 && _groupSize == 100,
                    "expected 1,000 unique baked units and ten full groups");
                float minimum = _separation.Measure(_positions);
                _summary.initialMinimumSeparation = float.IsPositiveInfinity(minimum) ? -1 : minimum;
                _admission.Advance(AdmissionPhase.Geometry, _grid.Size.Equals(new int2(160, 128)) &&
                    _grid.CellSize == 1 && minimum >= BenchmarkSeparation.Minimum, "open grid and actual initial separation");
                AdmissionGate.ProbeOutput(_output);
                _admission.Advance(AdmissionPhase.Output, true, "exclusive output write probe");
            }
            if (_diagnostic)
            {
                _summary.minPostOverlapSeparation = float.PositiveInfinity;
                _summary.illegalGeometryCrossings = 0;
                _summary.routeHighWater = 0;
                _summary.saturatedSteps = 0;
            }

            _summary.gitCommit = Value(Environment.GetCommandLineArgs(), "-rts-git-commit") ?? "NA";
            _summary.buildSignature = Application.buildGUID;
            _summary.scenarioSignature = $"m1-fixed-100-v1/{scenario}/{_warmup}/{_measurement}/30Hz";
            if (_capacity)
            {
                _summary.schemaRevision = 1;
                _summary.measurementVersion = "8.10-M2-B2";
                _summary.scenarioSignature = $"m2-capacity-v1/{scenario}/{_units.Length}/160x128/1.1/{_warmup}/{_measurement}/30Hz";
                _summary.formationSlotValidation = "pending";
                _summary.safetyCoverage = _diagnostic ? "All post-Overlap endpoints; Movement Apply and swept unit pairs NA" : "NA";
                _summary.safetySampling = _diagnostic ? "Bucketed endpoint separation and open-grid bounds" : "NA";
                _summary.separationQueryRadius = _diagnostic ? BenchmarkSeparation.Radius : -1;
                if (_k1) _summary.schemaRevision = 2;
            }
            _summary.samplingMode = _diagnostic ? "Diagnostic" : _observe ? "Performance" : "Off";
            _navigation.ObserveCapacity = _observe;
            _recovery.ObserveRecovery = _observe;
            if (_diagnostic)
            {
                _recoveryEvents = new RecoveryEventBuffer(4096);
                _recovery.RecoveryObserved = RecordRecovery;
            }

            _capture = new GameplayBenchmarkCapture();
            _priorRate = _group.RateManager;
            _step = -_warmup - 1;
            _clock.Start();
            _running = true;
            _group.SetRateManagerCreateAllocator(new BenchmarkRate(this));
        }

        private IEnumerator ValidateAdmissionFrame()
        {
            // Let the sorted simulation publish an idle snapshot before the first GPU readback.
            while (_running && _navigation.Capacity.Step == 0) yield return null;
            if (!_running) yield break;
            try
            {
                var capacity = _navigation.Capacity;
                _summary.admissionSnapshotStep = capacity.Step;
                _summary.admissionOwners = capacity.Owners;
                _summary.admissionFreeSlots = capacity.FreeSlots;
                _summary.admissionReservations = capacity.Reservations;
                _admission.Advance(AdmissionPhase.Capacity, AdmissionGate.IdlePool(capacity),
                    "live navigation snapshot has unexpected owners, slots or pending work");
            }
            catch (Exception exception)
            {
                _error = exception.Message;
                yield break;
            }
            for (int attempt = 0; attempt < 3 && _running; attempt++)
            {
                yield return new WaitForEndOfFrame();
                if (!_running || _error != null) yield break;
                Texture2D image = null;
                try
                {
                    image = ScreenCapture.CaptureScreenshotAsTexture();
                    _summary.admissionPixels = image != null ? AdmissionGate.UnitPixels(image.GetPixels32()) : 0;
                    if (_summary.admissionPixels >= 32 && image.width == 1920 && image.height == 1080)
                    {
                        _admission.Advance(AdmissionPhase.Render, true, "visible ECS unit pixels");
                        File.WriteAllBytes(Path.Combine(_output, "admission.png"), image.EncodeToPNG());
                        _admission.Advance(AdmissionPhase.Passed, true, "all pre-command stages complete");
                        _summary.admissionPhase = _admission.Phase.ToString();
                        File.WriteAllText(Path.Combine(_output, "admission.json"), JsonUtility.ToJson(new AdmissionEvidence
                        {
                            phase = _summary.admissionPhase, units = _units.Length, snapshotStep = _summary.admissionSnapshotStep,
                            owners = _summary.admissionOwners, freeSlots = _summary.admissionFreeSlots,
                            reservations = _summary.admissionReservations, unitPixels = _summary.admissionPixels,
                            minimumSeparation = _summary.initialMinimumSeparation
                        }, true));
                        yield break;
                    }
                }
                catch (Exception exception) { _error = "K1 admission render capture: " + exception.Message; }
                finally { if (image != null) Destroy(image); }
                if (_error != null) yield break;
                yield return new WaitForSecondsRealtime(.1f);
            }
            _error = "K1 admission Render rejected: no valid 1920x1080 unit pixels in three attempts.";
        }

        private string VerifySystemChain()
        {
            using var sorted = _group.GetAllSystems();
            var spine = new[] { _world.GetExistingSystemManaged<UnitSpawnSystem>().SystemHandle,
                _commands.SystemHandle, _navigation.SystemHandle, _recovery.SystemHandle,
                _world.GetExistingSystemManaged<UnitArrivalSystem>().SystemHandle,
                _world.GetExistingSystemManaged<UnitWaitingProbeSystem>().SystemHandle,
                _world.GetExistingSystemManaged<UnitMovementSystem>().SystemHandle,
                _world.GetExistingSystemManaged<UnitOverlapResolutionSystem>().SystemHandle,
                _world.GetExistingSystemManaged<UnitStuckDetectionSystem>().SystemHandle,
                _world.GetExistingSystemManaged<TransformSystemGroup>().SystemHandle };
            var names = new System.Collections.Generic.List<string>();
            int found = 0, spatial = -1, recovery = -1;
            var spatialHandle = _world.GetExistingSystemManaged<UnitSpatialGridSystem>().SystemHandle;
            for (int i = 0; i < sorted.Length; i++)
            {
                var handle = sorted[i];
                if (found < spine.Length && handle.Equals(spine[found])) found++;
                if (handle.Equals(spatialHandle)) spatial = i;
                if (handle.Equals(_recovery.SystemHandle)) recovery = i;
                var type = _world.Unmanaged.GetSystemTypeIndex(handle);
                names.Add(_world.GetExistingSystemManaged(type)?.GetType().Name ?? type.ToString());
            }
            if (found != spine.Length || spatial < 0 || spatial >= recovery)
                throw new InvalidOperationException("The sorted simulation group is missing a benchmark dependency.");
            return string.Join(" > ", names);
        }

        private sealed class BenchmarkRate : IRateManager
        {
            private readonly GameplayBenchmarkRunner _owner;
            private readonly RateUtils.FixedRateCatchUpManager _rate = new RateUtils.FixedRateCatchUpManager(GameplayBenchmarkInput.Delta);
            private bool _previous;
            internal BenchmarkRate(GameplayBenchmarkRunner owner) => _owner = owner;
            public float Timestep { get => _rate.Timestep; set => _rate.Timestep = value; }

            public bool ShouldGroupUpdate(ComponentSystemGroup group)
            {
                if (_previous && _owner._running)
                {
                    try { _owner.AfterStep(); }
                    catch (Exception exception)
                    {
                        _owner._error = $"Step {_owner._step}: {exception}";
                        if (_owner._k1) group.World.QuitUpdate = true;
                    }
                }
                bool update = _rate.ShouldGroupUpdate(group);
                _previous = update;
                if (update && _owner._running)
                {
                    _owner._frameSteps++;
                    if (_owner._step < _owner._measurement) _owner._step++;
                    try
                    {
                        if (_owner._error == null) _owner.IssueScheduledCommand();
                    }
                    catch (Exception exception)
                    {
                        _owner._error = $"Step {_owner._step}: {exception}";
                        if (_owner._k1) group.World.QuitUpdate = true;
                    }
                }
                return update;
            }
        }

        private void IssueScheduledCommand()
        {
            _commandAtStep = -1;
            if (_step < 0 || _step >= _measurement) return;
            var manager = _world.EntityManager;
            if (_recapture != null)
            {
                if (_step == 0)
                    _commands.IssueMove(new float3(GameplayBenchmarkInput.RecaptureClick.x, 0, GameplayBenchmarkInput.RecaptureClick.y),
                        GameplayBenchmarkInput.Spacing);
                return;
            }
            if (!_capacity)
            {
                if (_step != 0) return;
                foreach (Entity unit in _units) manager.SetComponentEnabled<UnitSelected>(unit, true);
                _commands.IssueMove(GameplayBenchmarkInput.Destination, GameplayBenchmarkInput.Spacing);
                _summary.commandStep = 0;
                return;
            }

            int next = _commandsIssued;
            if (next >= _commandSamples.Length || _step != next * GameplayBenchmarkInput.CapacityCommandInterval) return;
            if (_k1)
                _admission.Advance(AdmissionPhase.Dispatched, _commandSamples.Length == 1 && _units.Length == 1000 &&
                    AdmissionGate.IdlePool(_navigation.Capacity) && _navigation.NavigationEnabled &&
                    _navigation.GridReady && !_navigation.FlowEnabled && !_recovery.FinalApproachEnabled,
                    "gate, live idle pool and A* flags must all pass before command");
            int group = !_batched ? -1 : _small ? next : GameplayBenchmarkInput.CapacityGroupAtBatch(next);
            float2 click = group < 0 ? GameplayBenchmarkInput.CapacityCommonDestination :
                GameplayBenchmarkInput.CapacitySpawnCenter(_small, group) + new float2(0, 48);
            int selected = 0;
            for (int i = 0; i < _units.Length; i++)
            {
                bool select = group < 0 || i / _groupSize == group;
                manager.SetComponentEnabled<UnitSelected>(_units[i], select);
                if (!select) continue;
                if (_expectedCommands[i] != 0) throw new InvalidOperationException("Capacity command selects a previous recipient.");
                _expectedCommands[i] = next + 1;
                selected++;
            }
            _commands.IssueMove(new float3(click.x, 0, click.y), GameplayBenchmarkInput.CapacitySpacing);
            _commandAtStep = next;
            _commandsIssued++;
            _commandSamples[next] = new CommandSample
            {
                Step = _step, Frame = Time.frameCount, Seconds = _clock.Elapsed.TotalSeconds,
                Group = group, Selected = selected, Click = click
            };
            if (next == 0) _summary.commandStep = _step;
            _summary.commandsIssued = _commandsIssued;
            _summary.selectedUnitsTotal += selected;
        }

        private bool VerifyFormation(int index, UnitArrivalState arrival, UnitNavigationState nav)
        {
            bool commanded = !_capacity || _expectedCommands[index] != 0;
            if (!commanded)
            {
                if (arrival.HasCommand || nav.Command != 0)
                    throw new InvalidOperationException("A capacity command affected an unselected group.");
                return false;
            }
            if (!arrival.HasCommand || !_grid.TryWorldToCell(arrival.OriginalSlot, out var slot) ||
                !_grid.AsReadOnly().IsWalkable(slot))
                throw new InvalidOperationException("Command did not publish valid Formation slots.");
            if (!_capacity) return true;

            ref var sample = ref _samples[index];
            if (sample.CommandVersion == 0)
            {
                if (_commandAtStep < 0 || _expectedCommands[index] != _commandAtStep + 1 ||
                    !_publishedGoalCells.Add(slot) || arrival.CommandVersion != 1)
                    throw new InvalidOperationException("Unexpected command version or duplicate capacity goal cell.");
                _commandSamples[_commandAtStep].Commanded++;
                sample.CommandVersion = arrival.CommandVersion;
            }
            else if (arrival.CommandVersion != sample.CommandVersion || !arrival.OriginalSlot.Equals(sample.OriginalSlot))
                throw new InvalidOperationException("A later capacity command changed an earlier group's slot or version.");

            if (nav.Command != (ulong)_expectedCommands[index])
                throw new InvalidOperationException("Capacity command ownership does not match the scheduled group.");
            if (_k1 && !nav.CommandClick.xz.Equals(GameplayBenchmarkInput.CapacityCommonDestination))
                throw new InvalidOperationException("Unexpected K1 command click.");
            return true;
        }

        private void AfterStep()
        {
            if (_step < 0 || _step >= _measurement || _error != null) return;
            if (_recapture != null)
            {
                SampleRecapture();
                return;
            }
            var manager = _world.EntityManager;
            int owners = -1;
            if (_diagnostic || _step == _measurement - 1 || _commandAtStep >= 0)
            {
                owners = 0;
                manager.CompleteDependencyBeforeRO<LocalTransform>();
                manager.CompleteDependencyBeforeRO<UnitArrivalState>();
                int completed = 0;
                int invalidPositions = 0;
                for (int i = 0; i < _units.Length; i++)
                {
                    Entity unit = _units[i];
                    var nav = manager.GetComponentData<UnitNavigationState>(unit);
                    if (_navigation.OwnsRoute(nav)) owners++;
                    var arrival = manager.GetComponentData<UnitArrivalState>(unit);
                    var position = manager.GetComponentData<LocalTransform>(unit).Position.xz;
                    ref var sample = ref _samples[i];
                    bool commanded = VerifyFormation(i, arrival, nav);
                    bool done = commanded && (arrival.Status is ArrivalStatus.OriginalCompleted or ArrivalStatus.AlternativeCompleted);
                    if (done)
                    {
                        completed++;
                        if (_diagnostic && sample.ArrivalStep < 0) sample.ArrivalStep = _step;
                    }
                    if (_diagnostic)
                    {
                        if (_wallCase && CrossesWall(_positions[i], position))
                            _summary.illegalGeometryCrossings++;
                        if (_capacity && (!_grid.TryWorldToCell(position, out _) || !math.all(math.isfinite(position))))
                            invalidPositions++;
                        if (!_capacity)
                            for (int j = 0; j < i; j++)
                                _summary.minPostOverlapSeparation = math.min(_summary.minPostOverlapSeparation, math.distance(position, _positions[j]));
                        if (commanded)
                        {
                            float distance = math.distance(position, arrival.OriginalSlot);
                            if (sample.Best - distance >= .01f || done)
                            {
                                sample.Best = distance;
                                sample.Idle = 0;
                            }
                            else sample.LongestIdle = math.max(sample.LongestIdle, ++sample.Idle);
                        }
                    }
                    _positions[i] = position;
                    sample.Position = position;
                    sample.OriginalSlot = arrival.OriginalSlot;
                    sample.Arrival = arrival;
                    sample.Navigation = nav;
                }
                if (_commandAtStep >= 0)
                {
                    var command = _commandSamples[_commandAtStep];
                    if (command.Commanded != command.Selected)
                        throw new InvalidOperationException("Observed capacity recipients do not match selection.");
                    _summary.commandedUnitsTotal += command.Commanded;
                    if (_summary.commandedUnitsTotal == _units.Length) _summary.formationSlotValidation = "all_original_slots_valid";
                }
                if (_diagnostic)
                {
                    _summary.illegalGeometryCrossings += invalidPositions;
                    if (_k1) SampleK1Safety(invalidPositions);
                    else if (_separation != null && _summary.illegalGeometryCrossings == 0)
                        _summary.minPostOverlapSeparation = math.min(_summary.minPostOverlapSeparation, _separation.Measure(_positions));
                    _summary.safetyEndpointSteps++;
                    _summary.routeHighWater = math.max(_summary.routeHighWater, owners);
                    if (owners == UnitNavigationSystem.RouteSlots) _summary.saturatedSteps++;
                    if (completed > 0 && _summary.firstCompletionStep < 0) _summary.firstCompletionStep = _step;
                    if (completed == _units.Length && _summary.allCompletedStep < 0) _summary.allCompletedStep = _step;
                    if (_summary.minPostOverlapSeparation < .69998f || _summary.illegalGeometryCrossings > 0)
                        throw new InvalidOperationException("Benchmark diagnostic safety check failed.");
                }
            }
            _nav[_navCount++] = new NavigationSample
            {
                Step = _step, Frame = Time.frameCount, Seconds = _clock.Elapsed.TotalSeconds, Submitted = _navigation.Submitted,
                Observation = _navigation.Capacity,
                F2Started = _recovery.SearchesStarted, F2Found = _recovery.SearchesFound,
                F2Discarded = _recovery.DiscardedResults, F2Failed = _recovery.ObservedFailures,
                F2Accepted = _recovery.ObservedAcceptances, F2Reattached = _recovery.ObservedReattachments,
                F2NoReattach = _recovery.NoReattachCount, F2Budget = _recovery.BudgetExceededCount,
                F2QueueFull = _recovery.QueueFullCount, F2QueuePeak = _recovery.QueuePeak,
                Pending = _navigation.PendingCount, Waiting = _navigation.Backpressure, Owners = owners,
                Capacity = _navigation.CapacityFailures, PoolBytes = (int)_navigation.RouteBytes,
                UpdateMs = _navigation.LastUpdateMilliseconds,
                LastRequestResultMs = _navigation.LastLatencyTicks > 0
                    ? _navigation.LastLatencyTicks * 1000d / Stopwatch.Frequency : double.NaN
            };
            if (_k1)
            {
                var snapshot = _navigation.Capacity;
                if (snapshot.Owners != owners || snapshot.Owners + snapshot.FreeSlots != 128 ||
                    snapshot.Reservations != _navigation.PendingCount)
                    throw new InvalidOperationException("K1 live navigation counters disagree with the diagnostic scan.");
            }
            _summary.lastValidStep = _step;
        }

        private void SampleK1Safety(int invalid)
        {
            long began = Stopwatch.GetTimestamp();
            var pairs = invalid == 0 ? _separation.Collect(_positions) : new BenchmarkSeparation.Sample
            {
                First = -1, Second = -1, MinimumDistance = float.NaN, ViolationDistance = float.NaN
            };
            _safety[_safetyCount++] = new SafetySample
            {
                Pairs = pairs, Step = _step, Units = _positions.Length, Invalid = invalid,
                Milliseconds = (Stopwatch.GetTimestamp() - began) * 1000d / Stopwatch.Frequency,
                FirstPosition = pairs.First >= 0 ? _positions[pairs.First] : new float2(float.NaN),
                SecondPosition = pairs.Second >= 0 ? _positions[pairs.Second] : new float2(float.NaN)
            };
            if (invalid == 0) _summary.minPostOverlapSeparation = math.min(_summary.minPostOverlapSeparation, pairs.MinimumDistance);
        }

        private static bool CrossesWall(float2 from, float2 to)
        {
            float2 min = new float2(12.00001f, 23.00001f), max = new float2(29.99999f, 23.99999f);
            float2 delta = to - from;
            float entry = 0, exit = 1;
            for (int i = 0; i < 2; i++)
            {
                if (math.abs(delta[i]) < .0000001f)
                {
                    if (from[i] < min[i] || from[i] > max[i]) return false;
                    continue;
                }
                float a = (min[i] - from[i]) / delta[i], b = (max[i] - from[i]) / delta[i];
                entry = math.max(entry, math.min(a, b));
                exit = math.min(exit, math.max(a, b));
                if (entry > exit) return false;
            }
            return true;
        }

        private void LateUpdate()
        {
            if (!_running) return;
            double now = _clock.Elapsed.TotalSeconds;
            if (_k1 && _error == null)
            {
                double backlog = math.max(0, now - (_step + _warmup + 1) * (double)GameplayBenchmarkInput.Delta);
                _summary.peakSimulationBacklogSeconds = math.max(_summary.peakSimulationBacklogSeconds, backlog);
                if (backlog <= 5) _backlogSince = -1;
                else if (_backlogSince < 0) _backlogSince = now;
                else if (now - _backlogSince >= 3) _error = "K1 simulated time remained over five seconds behind wall clock for three seconds.";
                if ((int)_admission.Phase < (int)AdmissionPhase.Passed && Time.realtimeSinceStartupAsDouble >= 60)
                    _error = "K1 startup/admission exceeded 60 seconds.";
            }
            _capture.Record(Time.frameCount, _step, _frameSteps, now, (now - _lastFrame) * 1000);
            if ((_capacity || _recapture != null) && _capture.Full) _error ??= "Benchmark frame buffer reached its limit.";
            if (_recapture != null)
                _recapture.peakBacklog = math.max(_recapture.peakBacklog, now - (_step + _warmup + 1) * (double)GameplayBenchmarkInput.Delta);
            _frameSteps = 0;
            _lastFrame = now;
            if (_error != null || _step >= _measurement - 1 || _recapture is { terminal: true })
            {
                _running = false;
                _group.RateManager = _priorRate;
                StartCoroutine(_recapture == null ? Finish() : FinishRecapture());
            }
            else if (now > (_recapture != null ? 20 : _capacity ? 90 : 120))
                _error = "Benchmark exceeded its wall-clock limit.";
        }

        private IEnumerator Finish()
        {
            Directory.CreateDirectory(_output);
            _capture.Export(Path.Combine(_output, "frames.csv"), _summary);
            using (var writer = new StreamWriter(Path.Combine(_output, "navigation.csv")))
            {
                writer.WriteLine("step,render_frame,wall_s,submitted,pending,legacy_backpressure,verified_owner_scan,legacy_capacity_units,route_pool_bytes,navigation_update_ms,last_request_to_result_ms,snapshot_phase,navigation_update,owners,free_slots,reservations,waiting_for_path_before_dispatch,admission_limited_at_dispatch,scheduler_limited_at_submit,scheduler_queued,scheduler_running,scheduler_ready_before_consume,copied,attached,allocated,released,reused,owner_high_water,timed_releases,released_occupancy_sim_s,capacity_timeouts,timeout_admission,timeout_scheduler_queued,timeout_pending_result,timeout_unknown,result_capacity_failures,cancelled,invalidated,f2_started,f2_found,f2_failed,f2_discarded,f2_accepted,f2_executed,f2_reattached,f2_no_reattach,f2_budget,f2_queue_full,f2_queue_peak");
                for (int i = 0; i < _navCount; i++)
                {
                    var n = _nav[i];
                    var s = n.Observation;
                    writer.Write($"{n.Step},{n.Frame},{N(n.Seconds)},{n.Submitted},{n.Pending},{n.Waiting},{Optional(n.Owners)},{n.Capacity},{n.PoolBytes},{N(n.UpdateMs)},{N(n.LastRequestResultMs)},");
                    if (!_observe || s.Step == 0)
                    {
                        const int observationColumns = 38;
                        for (int column = 0; column < observationColumns; column++)
                            writer.Write(column == 0 ? "NA" : ",NA");
                        writer.WriteLine();
                        continue;
                    }
                    writer.Write($"AfterCollect,{s.Step},{s.Owners},{s.FreeSlots},{s.Reservations},{s.WaitingForPath},{s.AdmissionLimited},{s.SchedulerLimited},{s.Queued},{s.Running},{s.ReadyBeforeConsumption},");
                    writer.Write($"{s.Copied},{s.Attached},{s.Allocated},{s.Released},{s.Reused},{s.HighWater},{s.TimedReleases},{N(s.ReleasedOccupancySeconds)},");
                    writer.Write($"{s.Timeouts},{s.AdmissionTimeouts},{s.SchedulerTimeouts},{s.ResultTimeouts},{s.UnknownTimeouts},{s.ResultCapacityFailures},{s.Cancelled},{s.Invalidated},");
                    writer.WriteLine($"{n.F2Started},{n.F2Found},{n.F2Failed},{n.F2Discarded},{n.F2Accepted},NA,{n.F2Reattached},{n.F2NoReattach},{n.F2Budget},{n.F2QueueFull},{n.F2QueuePeak}");
                }
            }
            ExportRecoveryEvents();
            if (_capacity) ExportCapacityCommands();
            if (_k1) ExportSafety();
            using (var writer = new StreamWriter(Path.Combine(_output, "units.csv")))
            {
                writer.WriteLine("unit_id,original_x,original_z,position_x,position_z,arrival_status,navigation_status,arrival_step,command_to_arrival_sim_s,longest_no_progress_s");
                for (int i = 0; i < _samples.Length; i++)
                {
                    var s = _samples[i];
                    if (s.Arrival.Status == ArrivalStatus.OriginalCompleted) _summary.original++;
                    if (s.Arrival.Status == ArrivalStatus.AlternativeCompleted) _summary.alternative++;
                    int commandStep = _capacity && _expectedCommands[i] != 0 ? _commandSamples[_expectedCommands[i] - 1].Step : 0;
                    writer.WriteLine($"{_unitIds[i]},{N(s.OriginalSlot.x)},{N(s.OriginalSlot.y)},{N(s.Position.x)},{N(s.Position.y)},{s.Arrival.Status},{s.Navigation.Status},{Optional(s.ArrivalStep)},{(s.ArrivalStep < 0 ? "NA" : N((s.ArrivalStep - commandStep + 1) * GameplayBenchmarkInput.Delta))},{(_diagnostic ? N(s.LongestIdle * GameplayBenchmarkInput.Delta) : "NA")}");
                    if (_capacity && s.CommandVersion != 0 &&
                        math.distancesq(s.Position, GameplayBenchmarkInput.CapacitySpawnPosition(_small, i)) > .01f)
                        _summary.movedUnits++;
                }
            }
            _summary.incomplete = _units.Length - _summary.original - _summary.alternative;
            _summary.submitted = _navigation.Submitted;
            _summary.capacityExceeded = _navigation.CapacityFailures;
            _summary.f2Searches = _recovery.SearchesStarted;
            _summary.measurementWallSeconds = _navCount > 1 ? _nav[_navCount - 1].Seconds - _nav[0].Seconds : 0;
            _summary.realtimeSimulation = _navCount < _measurement ? "incomplete" :
                _summary.measurementWallSeconds > (_measurement - 1) * GameplayBenchmarkInput.Delta * 1.10 ? "failed_10_percent_wall_budget" : "within_10_percent_wall_budget";
            _summary.result = _error ?? "completed_window";
            if (_k1)
            {
                _summary.admissionPhase = _admission.Phase.ToString();
                _summary.abortReason = _error ?? "NA";
                _summary.dataIntegrity = _error == null && _navCount == _measurement && !_summary.frameBufferFull
                    ? "completed_window" : "partial";
                _summary.realtimeSimulationFactor = _summary.measurementWallSeconds > 0
                    ? (_navCount - 1) * GameplayBenchmarkInput.Delta / _summary.measurementWallSeconds : -1;
            }
            if (_capacity && float.IsPositiveInfinity(_summary.minPostOverlapSeparation))
            {
                _summary.minPostOverlapSeparation = -1;
                _summary.safetyCoverage += " (no pair within query radius)";
            }
            File.WriteAllText(Path.Combine(_output, "run.json"), JsonUtility.ToJson(_summary, true));
            if (_screenshot && _error == null)
            {
                yield return new WaitForEndOfFrame();
                var image = ScreenCapture.CaptureScreenshotAsTexture();
                File.WriteAllBytes(Path.Combine(_output, "smoke.png"), image.EncodeToPNG());
                Destroy(image);
            }
            if (_error != null) Debug.LogError(_error);
            Application.Quit(_error == null ? 0 : 1);
        }

        private static string N(double value) => GameplayBenchmarkCapture.Number(value);

        [Serializable]
        private sealed class RecaptureRun
        {
            public string scenario, scenarioSignature, status, abortReason;
            public string captureOutcome = "NA", searchResult = "NA";
            public string probeTiming = "seeded_request; policy offset recorded, natural dispatch not claimed";
            public string movementCoverage = "Post-Overlap endpoints; Movement Apply and swept unit safety NA";
            public string captureDuration = "NA", allocation = "NA";
            public bool requestedFlag, actualFlag, querySucceeded, firstOverflow, filteredOverflow;
            public bool found, accepted, reattached, discarded, movedDuringDetour;
            public int actualUnitCount, entityIndex, entityVersion, recipients, dispatchStep = -1, lastStep = -1;
            public int actualNeighbors = -1, firstEnumerated, secondEnumerated, recaptures, retained, excluded, expanded = -1;
            public int workers, invalidPositions, violatingPairs, unitPixels;
            public long firstCandidates, secondCandidates, gridVersion, workspacePayloadBytes;
            public const int WorkspaceIncrementBytes = 40;
            public int workspaceIncrementBytes = WorkspaceIncrementBytes;
            public int eventCount, dropped, eventCapacity;
            public ulong unitId, request, command, routeVersion;
            public uint targetVersion, probeCount;
            public float policyProbeOffset, minimumSeparation = float.PositiveInfinity, detourTravel, diameter;
            public double nextProbe, peakBacklog;
            public Vector2 queryOrigin, searchTarget, lastRouteAnchor;
            public Vector2[] dispatchPositions;
            public ulong[] stableUnitIds;
            internal bool queued, terminal;
            internal float2 previous;
            internal UnitStats actorStats;
            internal readonly StringBuilder trace = new StringBuilder(
                "step,position_x,position_z,nav_status,recovery_phase,slot_version,minimum_separation,checked_pairs,violations\n");
            internal MethodInfo enqueue;
            internal NavigationLocalDetourSearch.Workspace[] workspaces;
        }

        private IEnumerator StartRecapture(string scenario)
        {
            if (_output == null || GameplayBenchmarkInput.RecaptureProfile(scenario) != _profile)
            {
                Fail("Recapture scenario does not match its baked scene or has no output directory.");
                yield break;
            }
            try { AdmissionGate.ProbeOutput(_output); }
            catch (Exception ex) { Fail(ex.Message); yield break; }
            QualitySettings.SetQualityLevel(Array.IndexOf(QualitySettings.names, "PC"), true);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.runInBackground = true;
            Screen.SetResolution(1920, 1080, FullScreenMode.Windowed);
            _world = World.DefaultGameObjectInjectionWorld;
            var expected = GameplayBenchmarkInput.RecaptureSpawns(_profile);
            using var query = _world.EntityManager.CreateEntityQuery(typeof(PrototypeUnit), typeof(LocalTransform));
            double deadline = Time.realtimeSinceStartupAsDouble + 20;
            while (query.CalculateEntityCount() != expected.Length && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            try { InitializeRecapture(query, expected, scenario); }
            catch (Exception ex) { Fail(ex.ToString()); }
        }

        private void InitializeRecapture(EntityQuery query, Vector3[] expected, string scenario)
        {
            using var entities = query.ToEntityArray(Allocator.Temp);
            if (entities.Length != expected.Length) throw new InvalidOperationException("Unexpected real ECS spawn count.");
            var manager = _world.EntityManager;
            _group = _world.GetExistingSystemManaged<SimulationSystemGroup>();
            _commands = _world.GetExistingSystemManaged<UnitMoveCommandSystem>();
            _navigation = _world.GetExistingSystemManaged<UnitNavigationSystem>();
            _recovery = _world.GetExistingSystemManaged<UnitNavigationRecoverySystem>();
            if (_recovery.ConservativeSnapshotRecaptureEnabled)
                throw new InvalidOperationException("Unexpected recapture flag at world startup.");
            _units = new Entity[expected.Length];
            _unitIds = new ulong[expected.Length];
            _positions = new float2[expected.Length];
            _grid = GameplayBenchmarkInput.CreateRecaptureGrid();
            _separation = new BenchmarkSeparation(_grid.Size, expected.Length);
            using var spatialUnits = manager.CreateEntityQuery(ComponentType.ReadOnly<UnitTag>());
            if (spatialUnits.CalculateEntityCount() != expected.Length)
                throw new InvalidOperationException("Unexpected spatial-grid participants.");
            var seenIds = new HashSet<ulong>();
            int renderable = 0;
            foreach (Entity unit in entities)
            {
                var position = manager.GetComponentData<LocalTransform>(unit).Position;
                int index = Array.FindIndex(expected, point => math.distancesq(position, (float3)point) < .000001f);
                ulong id = manager.GetComponentData<UnitId>(unit).Value;
                if (index < 0 || _units[index] != Entity.Null || id == 0 || !seenIds.Add(id))
                    throw new InvalidOperationException("Unexpected spawn mapping or UnitId.");
                _units[index] = unit;
                _unitIds[index] = id;
                _positions[index] = position.xz;
                manager.SetComponentEnabled<UnitSelected>(unit, index == 0);
                if (manager.HasComponent<MaterialMeshInfo>(unit) && manager.HasComponent<WorldRenderBounds>(unit))
                    renderable++;
            }
            if (renderable != expected.Length || Camera.main == null ||
                _world.GetExistingSystemManaged<EntitiesGraphicsSystem>() is not { Enabled: true })
                throw new InvalidOperationException("Missing real ECS rendering chain.");
            var actor = _units[0];
            bool flag = scenario is "R2" or "R3" or "R4ON";
            _recapture = new RecaptureRun
            {
                scenario = scenario, scenarioSignature = $"m2-b9-rec-v1/{_profile}/{scenario}/{expected.Length}/36x36/30Hz",
                requestedFlag = flag, actualUnitCount = expected.Length, entityIndex = actor.Index, entityVersion = actor.Version,
                unitId = _unitIds[0], stableUnitIds = _unitIds, actorStats = manager.GetComponentData<UnitStats>(actor),
                enqueue = typeof(UnitNavigationRecoverySystem).GetMethod("Enqueue", BindingFlags.Instance | BindingFlags.NonPublic),
                workspaces = (NavigationLocalDetourSearch.Workspace[])typeof(UnitNavigationRecoverySystem)
                    .GetField("_workspaces", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_recovery)
            };
            if (_recapture.enqueue == null || _recapture.workspaces == null || _recapture.workspaces.Length != 2)
                throw new InvalidOperationException("The validated, single-request fixture seam is unavailable.");
            _recapture.workers = _recapture.workspaces.Length;
            _recapture.workspacePayloadBytes = NavigationLocalDetourSearch.Workspace.PayloadBytes;
            _recapture.diameter = 2 * _world.GetExistingSystemManaged<UnitMovementSystem>().CollisionRadius;
            _recapture.policyProbeOffset = (math.hash(new int2(actor.Index, actor.Version)) & 255u) *
                (1f / 255f) * _world.GetExistingSystemManaged<UnitStuckDetectionSystem>().Settings.ProbeInterval;
            _recapture.minimumSeparation = _separation.Measure(_positions);
            if (_recapture.minimumSeparation < BenchmarkSeparation.Minimum)
                throw new InvalidOperationException("Invalid initial separation.");
            var stationaryActor = _recapture.actorStats;
            stationaryActor.MovementSpeed = 0;
            manager.SetComponentData(actor, stationaryActor);
            _commands.ConfigureFormation(default);
            _navigation.ConfigureFlowBackend(false);
            _navigation.Configure(true, _grid);
            _recovery.FinalApproachEnabled = false;
            _recovery.ConservativeSnapshotRecaptureEnabled = flag;
            _recapture.actualFlag = _recovery.ConservativeSnapshotRecaptureEnabled;
            _recovery.ObserveRecovery = true;
            _recoveryEvents = new RecoveryEventBuffer(256);
            _recovery.RecoveryObserved = ObserveRecapture;
            _summary = new RunSummary
            {
                scenario = scenario, scenarioSignature = _recapture.scenarioSignature, units = expected.Length,
                unity = Application.unityVersion, buildOptions = _buildOptions, buildSignature = Application.buildGUID,
                scriptingBackend = _scriptingBackend, graphicsApi = SystemInfo.graphicsDeviceType.ToString(),
                quality = QualitySettings.names[QualitySettings.GetQualityLevel()], development = Debug.isDebugBuild,
                width = Screen.width, height = Screen.height, systemOrder = VerifySystemChain(),
                measurementVersion = "8.10-M2-B9", samplingMode = "Diagnostic", diagnostic = true,
                warmupSteps = 12, measurementSteps = 240, fixedDeltaSeconds = GameplayBenchmarkInput.Delta,
                gitCommit = Value(Environment.GetCommandLineArgs(), "-rts-git-commit") ?? "NA",
                renderableEntities = renderable, safetyCoverage = _recapture.movementCoverage
            };
            _capture = new GameplayBenchmarkCapture();
            _priorRate = _group.RateManager;
            _warmup = _summary.warmupSteps;
            _measurement = _summary.measurementSteps;
            _step = -_warmup - 1;
            _clock.Start();
            _running = true;
            _group.SetRateManagerCreateAllocator(new BenchmarkRate(this));
        }

        private void SampleRecapture()
        {
            var run = _recapture;
            var manager = _world.EntityManager;
            Entity actor = _units[0];
            var nav = manager.GetComponentData<UnitNavigationState>(actor);
            for (int i = 0; i < _units.Length; i++)
            {
                _positions[i] = manager.GetComponentData<LocalTransform>(_units[i]).Position.xz;
                if (!_grid.TryWorldToCell(_positions[i], out var cell) || !_grid.AsReadOnly().IsWalkable(cell))
                    run.invalidPositions++;
            }
            if (run.invalidPositions != 0) throw new InvalidOperationException("Invalid post-Overlap grid position.");
            var sample = _separation.Collect(_positions);
            run.minimumSeparation = math.min(run.minimumSeparation, sample.MinimumDistance);
            run.violatingPairs += checked((int)sample.Violations);
            run.trace.AppendLine($"{_step},{N(_positions[0].x)},{N(_positions[0].y)},{nav.Status},{nav.Recovery.Phase},{nav.SlotVersion},{N(sample.MinimumDistance)},{sample.Candidates},{sample.Violations}");
            if (sample.Violations != 0) throw new InvalidOperationException("Unsafe post-Overlap separation.");
            run.lastStep = _step;
            if (_step == 0)
            {
                foreach (Entity unit in _units)
                    if (manager.IsComponentEnabled<UnitMoveTarget>(unit)) run.recipients++;
                if (run.recipients != 1 || !manager.IsComponentEnabled<UnitMoveTarget>(actor))
                    throw new InvalidOperationException("Command recipient mismatch.");
            }
            if (run.accepted && !run.terminal)
                run.detourTravel += math.distance(_positions[0], run.previous);
            run.previous = _positions[0];
            if (run.queued || nav.Status != NavigationMoveStatus.Following) return;
            if (!_navigation.OwnsRoute(nav) || !_positions[0].Equals(GameplayBenchmarkInput.RecaptureOrigin) ||
                !nav.Destination.Equals(GameplayBenchmarkInput.RecaptureClick) || nav.Command == 0)
                throw new InvalidOperationException("The real command did not reproduce the seeded route fixture.");
            run.queued = true;
            // The fixture seeds a recovery request through the same entry used by the B7 PlayMode test.
            // Search, attachment, movement and reattachment remain owned by production systems.
            object[] arguments = { nav, actor, 0ul, _world.Time.ElapsedTime };
            run.enqueue.Invoke(_recovery, arguments);
            manager.SetComponentData(actor, (UnitNavigationState)arguments[0]);
            var moving = run.actorStats;
            moving.MovementSpeed = 5;
            manager.SetComponentData(actor, moving);
        }

        private void ObserveRecapture(UnitNavigationRecoverySystem.RecoveryEvent entry)
        {
            RecordRecovery(entry);
            var run = _recapture;
            var manager = _world.EntityManager;
            var nav = manager.GetComponentData<UnitNavigationState>(entry.Entity);
            if (entry.Phase == UnitNavigationRecoverySystem.ObservedPhase.Started)
            {
                if (entry.Entity != _units[0] || run.request != 0)
                {
                    _error ??= "Unexpected recovery dispatch in the single-request fixture.";
                    return;
                }
                run.request = entry.Request;
                run.command = entry.Command;
                run.targetVersion = entry.Target;
                run.gridVersion = entry.Grid;
                run.routeVersion = nav.SlotVersion;
                run.dispatchStep = _step;
                run.dispatchPositions = new Vector2[_units.Length];
                for (int i = 0; i < _units.Length; i++)
                {
                    var position = manager.GetComponentData<LocalTransform>(_units[i]).Position;
                    run.dispatchPositions[i] = new Vector2(position.x, position.z);
                }
                run.queryOrigin = run.dispatchPositions[0];
                run.searchTarget = new Vector2(nav.Destination.x, nav.Destination.y);
                int end = math.min(nav.Count - 1, nav.Cursor + NavigationLocalDetourSearch.RouteLookAhead);
                if (_navigation.TryGetRouteCell(nav, end, out var cell))
                {
                    var endPoint = _grid.Center(cell);
                    run.lastRouteAnchor = new Vector2(endPoint.x, endPoint.y);
                }
                var progress = manager.GetComponentData<UnitMovementProgress>(entry.Entity);
                run.nextProbe = progress.NextProbe;
                run.probeCount = progress.ProbeCount;
                return;
            }
            if (entry.Request != run.request || entry.Entity != _units[0] || entry.Command != run.command ||
                entry.Target != run.targetVersion || entry.Grid != run.gridVersion || nav.SlotVersion != run.routeVersion)
            {
                _error ??= "Recovery event identity or route version mismatch.";
                return;
            }
            switch (entry.Phase)
            {
                case UnitNavigationRecoverySystem.ObservedPhase.Found:
                case UnitNavigationRecoverySystem.ObservedPhase.Failed:
                    if (run.workspaces[0] == null || run.workspaces[1] != null)
                    {
                        _error ??= "Unexpected workspace ownership.";
                        return;
                    }
                    var capture = run.workspaces[0].LastCapture;
                    run.firstCandidates = capture.FirstCandidates;
                    run.secondCandidates = capture.SecondCandidates;
                    run.firstEnumerated = capture.FirstEnumerated;
                    run.secondEnumerated = capture.SecondEnumerated;
                    run.recaptures = capture.Recaptures;
                    run.retained = capture.Retained;
                    run.excluded = capture.Excluded;
                    run.filteredOverflow = capture.FilterOverflow;
                    run.querySucceeded = capture.FirstEnumerated > 0;
                    run.firstOverflow = capture.FirstEnumerated == 65;
                    // Only the actor and its baked blocker cohort have UnitTag in this world.
                    // Encountering every member proves the count even on the early overflow path.
                    if (capture.FirstEnumerated == _units.Length - 1) run.actualNeighbors = capture.FirstEnumerated;
                    run.captureOutcome = run.firstOverflow ? "Overflow" : run.querySucceeded ? "Complete" : "Unknown";
                    run.searchResult = entry.Outcome.ToString();
                    run.expanded = entry.Expanded;
                    run.found = entry.Phase == UnitNavigationRecoverySystem.ObservedPhase.Found;
                    if (!run.found) run.terminal = true;
                    break;
                case UnitNavigationRecoverySystem.ObservedPhase.Accepted:
                    run.accepted = true;
                    var positionAtAttach = manager.GetComponentData<LocalTransform>(entry.Entity).Position;
                    run.previous = positionAtAttach.xz;
                    break;
                case UnitNavigationRecoverySystem.ObservedPhase.Reattached:
                    run.reattached = run.terminal = true;
                    break;
                case UnitNavigationRecoverySystem.ObservedPhase.Discarded:
                    run.discarded = run.terminal = true;
                    break;
                case UnitNavigationRecoverySystem.ObservedPhase.AttachmentRejected:
                    run.terminal = true;
                    break;
            }
        }

        private IEnumerator FinishRecapture()
        {
            var run = _recapture;
            _recovery.RecoveryObserved = null;
            bool validInput = run.actualNeighbors == _units.Length - 1 && run.querySucceeded &&
                run.queryOrigin.Equals(new Vector2(16.5f, 16.5f)) && run.requestedFlag == run.actualFlag;
            run.movedDuringDetour = run.detourTravel > .001f;
            run.eventCount = _recoveryEvents.Count;
            run.dropped = _recoveryEvents.Dropped;
            run.eventCapacity = _recoveryEvents.Samples.Length;
            run.status = _error != null ? "Aborted" : !validInput ? "InputInvalid" : !run.terminal ? "WindowExpired" : "Observed";
            run.abortReason = _error ?? "NA";
            _summary.result = run.status;
            _summary.width = Screen.width;
            _summary.height = Screen.height;
            _summary.measurementWallSeconds = _clock.Elapsed.TotalSeconds;
            _capture.Export(Path.Combine(_output, "frames.csv"), _summary);
            ExportRecoveryEvents();
            File.WriteAllText(Path.Combine(_output, "positions.csv"), run.trace.ToString());
            File.WriteAllText(Path.Combine(_output, "recapture.json"), JsonUtility.ToJson(run, true));
            yield return new WaitForEndOfFrame();
            var image = ScreenCapture.CaptureScreenshotAsTexture();
            if (image != null)
            {
                try
                {
                    run.unitPixels = AdmissionGate.UnitPixels(image.GetPixels32());
                    File.WriteAllBytes(Path.Combine(_output, "smoke.png"), image.EncodeToPNG());
                }
                finally { Destroy(image); }
            }
            File.WriteAllText(Path.Combine(_output, "recapture.json"), JsonUtility.ToJson(run, true));
            File.WriteAllText(Path.Combine(_output, "run.json"), JsonUtility.ToJson(_summary, true));
            Application.Quit(run.status == "Observed" && run.unitPixels > 0 ? 0 : 1);
        }
        private static string Optional(int value) => value < 0 ? "NA" : value.ToString();
        private static string Value(string[] args, string flag)
        {
            int index = Array.IndexOf(args, flag);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        private static void Fail(string message)
        {
            Debug.LogError(message);
            Application.Quit(1);
        }

        private void ExportRecoveryEvents()
        {
            if (_recoveryEvents == null) return;
            _summary.recoveryEventCapacity = _recoveryEvents.Samples.Length;
            _summary.recoveryEventCount = _recoveryEvents.Count;
            _summary.recoveryEventDropped = _recoveryEvents.Dropped;
            using var writer = new StreamWriter(Path.Combine(_output, "recovery-events.csv"));
            writer.WriteLine("step,render_frame,wall_s,phase,outcome,unit_id,entity,entity_version,request,command,target_version,grid_generation,expanded,queue_sim_s");
            for (int i = 0; i < _recoveryEvents.Count; i++)
            {
                var sample = _recoveryEvents.Samples[i];
                var e = sample.Event;
                writer.WriteLine($"{sample.Step},{sample.Frame},{N(sample.WallSeconds)},{e.Phase},{e.Outcome},{(e.Unit == 0 ? "NA" : e.Unit.ToString())},{e.Entity.Index},{e.Entity.Version},{e.Request},{e.Command},{e.Target},{e.Grid},{Optional(e.Expanded)},{N(e.QueueSeconds)}");
            }
        }

        private void ExportCapacityCommands()
        {
            using var commands = new StreamWriter(Path.Combine(_output, "commands.csv"));
            commands.WriteLine("command_id,step,render_frame,wall_s,group,selected,commanded,click_x,click_z");
            for (int i = 0; i < _commandsIssued; i++)
            {
                var c = _commandSamples[i];
                commands.WriteLine($"{i + 1},{c.Step},{c.Frame},{N(c.Seconds)},{(c.Group < 0 ? "all" : c.Group.ToString())},{c.Selected},{c.Commanded},{N(c.Click.x)},{N(c.Click.y)}");
            }
            using var members = new StreamWriter(Path.Combine(_output, "command-members.csv"));
            members.WriteLine("unit_id,group,scheduled_command,arrival_command_version,spawn_x,spawn_z");
            for (int i = 0; i < _units.Length; i++)
            {
                float2 spawn = GameplayBenchmarkInput.CapacitySpawnPosition(_small, i);
                members.WriteLine($"{_unitIds[i]},{i / _groupSize},{Optional(_expectedCommands[i] == 0 ? -1 : _expectedCommands[i])},{_samples[i].CommandVersion},{N(spawn.x)},{N(spawn.y)}");
            }
        }

        private void ExportSafety()
        {
            using var writer = new StreamWriter(Path.Combine(_output, "safety.csv"));
            writer.WriteLine("step,phase,checked_units,invalid_positions,candidate_pairs,duration_ms,min_distance,lower_bound,violating_pairs,first_unit,second_unit,first_x,first_z,second_x,second_z,distance,required_minimum,tolerance_floor");
            for (int i = 0; i < _safetyCount; i++)
            {
                var row = _safety[i];
                var p = row.Pairs;
                string first = p.First >= 0 ? _unitIds[p.First].ToString() : "NA";
                string second = p.Second >= 0 ? _unitIds[p.Second].ToString() : "NA";
                writer.WriteLine($"{row.Step},PostOverlap,{row.Units},{row.Invalid},{(row.Invalid == 0 ? p.Candidates.ToString() : "NA")},{N(row.Milliseconds)},{N(float.IsInfinity(p.MinimumDistance) ? double.NaN : p.MinimumDistance)},{N(float.IsPositiveInfinity(p.MinimumDistance) ? BenchmarkSeparation.Radius : double.NaN)},{(row.Invalid == 0 ? p.Violations.ToString() : "NA")},{first},{second},{N(row.FirstPosition.x)},{N(row.FirstPosition.y)},{N(row.SecondPosition.x)},{N(row.SecondPosition.y)},{N(p.ViolationDistance)},0.70,{N(BenchmarkSeparation.Minimum)}");
            }
        }

        private void OnDestroy()
        {
            if (_world is { IsCreated: true })
            {
                if (_running) _group.RateManager = _priorRate;
                if (_recovery != null)
                {
                    _recovery.RecoveryObserved = null;
                    _recovery.ObserveRecovery = false;
                    if (_recapture != null) _recovery.ConservativeSnapshotRecaptureEnabled = false;
                }
                if (_navigation != null)
                {
                    _navigation.ObserveCapacity = false;
                    _navigation.Configure(false, null);
                }
            }
            _grid?.Dispose();
            _capture?.Dispose();
        }
    }
}
