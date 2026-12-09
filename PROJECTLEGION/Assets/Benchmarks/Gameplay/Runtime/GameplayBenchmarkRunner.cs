using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using Unity.Collections;
using Unity.Entities;
using Unity.Rendering;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace ProjectLegion.Gameplay
{
    public sealed class GameplayBenchmarkRunner : MonoBehaviour
    {
        [SerializeField] private GameObject _wall;
        [SerializeField] private string _buildOptions;
        [SerializeField] private string _scriptingBackend;
        private World _world;
        private SimulationSystemGroup _group;
        private IRateManager _priorRate;
        private UnitNavigationSystem _navigation;
        private UnitMoveCommandSystem _commands;
        private UnitNavigationRecoverySystem _recovery;
        private NavigationGrid _grid;
        private GameplayBenchmarkCapture _capture;
        private readonly Stopwatch _clock = new Stopwatch();
        private readonly Entity[] _units = new Entity[GameplayBenchmarkInput.Count];
        private readonly UnitSample[] _samples = new UnitSample[GameplayBenchmarkInput.Count];
        private readonly NavigationSample[] _nav = new NavigationSample[GameplayBenchmarkInput.Measurement];
        private readonly float2[] _positions = new float2[GameplayBenchmarkInput.Count];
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
        private bool _diagnostic, _wallCase, _running, _screenshot;
        private int _step, _warmup, _measurement, _frameSteps, _navCount;
        private double _lastFrame;

        [Serializable]
        internal sealed class RunSummary
        {
            public string scenario, unity, buildOptions, scriptingBackend, burstAot, graphicsApi, gpu, cpu, quality, systemOrder;
            public int schemaVersion = 2;
            public string measurementVersion = "8.10-M2-B1";
            public string gitCommit, buildSignature, scenarioSignature, samplingMode;
            public string detourExecuted = "NA";
            public int recoveryEventCapacity, recoveryEventDropped, recoveryEventCount;
            public string initialization = "scene_and_baked_units_ready_before_warmup";
            public string gpuCounter = "NA_if_unavailable", schedulerQueueLatency = "NA";
            public string workerJobCosts = "NA", spatialSteeringMovementOverlapCosts = "NA", navigationNativeTotal = "NA";
            public string safetySampling, result, realtimeSimulation;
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
        }

        private IEnumerator Start()
        {
            string[] args = Environment.GetCommandLineArgs();
            string scenario = Value(args, "-rts-benchmark");
            _output = Value(args, "-rts-output");
            if (scenario == null || _output == null)
            {
                Fail("Use -rts-benchmark A|B|C -rts-output <directory>.");
                yield break;
            }
            if (scenario != "A" && scenario != "B" && scenario != "C")
            {
                Fail("Unknown benchmark scenario.");
                yield break;
            }
            bool smoke = Array.IndexOf(args, "-rts-smoke") >= 0;
            _diagnostic = Array.IndexOf(args, "-rts-diagnostic") >= 0;
            _observe = _diagnostic || Array.IndexOf(args, "-rts-observation-off") < 0;
            _screenshot = smoke;
            _wallCase = scenario == "C";
            _warmup = smoke ? 12 : GameplayBenchmarkInput.Warmup;
            _measurement = smoke ? 90 : GameplayBenchmarkInput.Measurement;
            QualitySettings.SetQualityLevel(Array.IndexOf(QualitySettings.names, "PC"), true);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.runInBackground = true;
            Screen.SetResolution(1920, 1080, FullScreenMode.Windowed);
            _wall.SetActive(_wallCase);
            yield return null;
            _world = World.DefaultGameObjectInjectionWorld;
            if (_world == null)
            {
                Fail("Default ECS world unavailable.");
                yield break;
            }
            using var query = _world.EntityManager.CreateEntityQuery(typeof(PrototypeUnit), typeof(LocalTransform));
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (query.CalculateEntityCount() != GameplayBenchmarkInput.Count && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            try
            {
                Initialize(query, scenario);
            }
            catch (Exception exception)
            {
                Fail(exception.ToString());
            }
        }

        private void Initialize(EntityQuery query, string scenario)
        {
            _world.EntityManager.CompleteDependencyBeforeRO<LocalTransform>();
            using var entities = query.ToEntityArray(Allocator.Temp);
            if (entities.Length != _units.Length) throw new InvalidOperationException("Baked spawn did not produce 100 units.");
            _group = _world.GetExistingSystemManaged<SimulationSystemGroup>();
            _commands = _world.GetExistingSystemManaged<UnitMoveCommandSystem>();
            _navigation = _world.GetExistingSystemManaged<UnitNavigationSystem>();
            _recovery = _world.GetExistingSystemManaged<UnitNavigationRecoverySystem>();
            _commands.ConfigureFormation(default);
            _navigation.ConfigureFlowBackend(false);
            _recovery.FinalApproachEnabled = false;
            _grid = GameplayBenchmarkInput.CreateGrid(_wallCase);
            GameplayBenchmarkInput.Validate(_grid);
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
            foreach (Entity entity in entities)
            {
                int index = checked((int)manager.GetComponentData<UnitId>(entity).Value - 1);
                if ((uint)index >= (uint)_units.Length || _units[index] != Entity.Null ||
                    math.distance(manager.GetComponentData<LocalTransform>(entity).Position.xz, GameplayBenchmarkInput.Start(index)) > .001f)
                    throw new InvalidOperationException("Baked spawn does not match the fixed benchmark input.");
                _units[index] = entity;
                _positions[index] = GameplayBenchmarkInput.Start(index);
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
                    catch (Exception exception) { _owner._error = exception.ToString(); }
                }
                bool update = _rate.ShouldGroupUpdate(group);
                _previous = update;
                if (update && _owner._running)
                {
                    _owner._frameSteps++;
                    if (_owner._step < _owner._measurement) _owner._step++;
                    if (_owner._step == 0)
                    {
                        var manager = _owner._world.EntityManager;
                        foreach (Entity unit in _owner._units) manager.SetComponentEnabled<UnitSelected>(unit, true);
                        _owner._commands.IssueMove(GameplayBenchmarkInput.Destination, GameplayBenchmarkInput.Spacing);
                        _owner._summary.commandStep = 0;
                    }
                }
                return update;
            }
        }

        private void AfterStep()
        {
            if (_step < 0 || _step >= _measurement || _error != null) return;
            var manager = _world.EntityManager;
            int owners = -1;
            if (_diagnostic || _step == _measurement - 1)
            {
                owners = 0;
                manager.CompleteDependencyBeforeRO<LocalTransform>();
                manager.CompleteDependencyBeforeRO<UnitArrivalState>();
                int completed = 0;
                for (int i = 0; i < _units.Length; i++)
                {
                    Entity unit = _units[i];
                    var nav = manager.GetComponentData<UnitNavigationState>(unit);
                    if (_navigation.OwnsRoute(nav)) owners++;
                    var arrival = manager.GetComponentData<UnitArrivalState>(unit);
                    var position = manager.GetComponentData<LocalTransform>(unit).Position.xz;
                    ref var sample = ref _samples[i];
                    if (!arrival.HasCommand || !_grid.TryWorldToCell(arrival.OriginalSlot, out var slot) ||
                        !_grid.AsReadOnly().IsWalkable(slot))
                        throw new InvalidOperationException("Command did not publish valid Formation slots.");
                    bool done = arrival.Status is ArrivalStatus.OriginalCompleted or ArrivalStatus.AlternativeCompleted;
                    if (done)
                    {
                        completed++;
                        if (_diagnostic && sample.ArrivalStep < 0) sample.ArrivalStep = _step;
                    }
                    if (_diagnostic)
                    {
                        if (_wallCase && CrossesWall(_positions[i], position))
                            _summary.illegalGeometryCrossings++;
                        for (int j = 0; j < i; j++)
                            _summary.minPostOverlapSeparation = math.min(_summary.minPostOverlapSeparation, math.distance(position, _positions[j]));
                        float distance = math.distance(position, arrival.OriginalSlot);
                        if (sample.Best - distance >= .01f || done)
                        {
                            sample.Best = distance;
                            sample.Idle = 0;
                        }
                        else sample.LongestIdle = math.max(sample.LongestIdle, ++sample.Idle);
                    }
                    _positions[i] = position;
                    sample.Position = position;
                    sample.OriginalSlot = arrival.OriginalSlot;
                    sample.Arrival = arrival;
                    sample.Navigation = nav;
                }
                if (_diagnostic)
                {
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
            _capture.Record(Time.frameCount, _step, _frameSteps, now, (now - _lastFrame) * 1000);
            _frameSteps = 0;
            _lastFrame = now;
            if (_error != null || _step >= _measurement - 1)
            {
                _running = false;
                _group.RateManager = _priorRate;
                StartCoroutine(Finish());
            }
            else if (now > 120)
                _error = "Benchmark exceeded the 120-second wall-clock limit.";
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
            using (var writer = new StreamWriter(Path.Combine(_output, "units.csv")))
            {
                writer.WriteLine("unit_id,original_x,original_z,position_x,position_z,arrival_status,navigation_status,arrival_step,command_to_arrival_sim_s,longest_no_progress_s");
                for (int i = 0; i < _samples.Length; i++)
                {
                    var s = _samples[i];
                    if (s.Arrival.Status == ArrivalStatus.OriginalCompleted) _summary.original++;
                    if (s.Arrival.Status == ArrivalStatus.AlternativeCompleted) _summary.alternative++;
                    writer.WriteLine($"{i + 1},{N(s.OriginalSlot.x)},{N(s.OriginalSlot.y)},{N(s.Position.x)},{N(s.Position.y)},{s.Arrival.Status},{s.Navigation.Status},{Optional(s.ArrivalStep)},{(s.ArrivalStep < 0 ? "NA" : N((s.ArrivalStep + 1) * GameplayBenchmarkInput.Delta))},{(_diagnostic ? N(s.LongestIdle * GameplayBenchmarkInput.Delta) : "NA")}");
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

        private void OnDestroy()
        {
            if (_world is { IsCreated: true })
            {
                if (_running) _group.RateManager = _priorRate;
                if (_recovery != null)
                {
                    _recovery.RecoveryObserved = null;
                    _recovery.ObserveRecovery = false;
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
