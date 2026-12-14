using System;
using System.Diagnostics;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay
{
    [Serializable]
    internal struct FormationNavigationHints
    {
        public bool Enabled;
        public float CrossLineZ;
        public float2 LeftExit, RightExit;
        public float InteractiveBudgetMilliseconds;

        internal bool Applies(float2 goal) => Enabled && InteractiveBudgetMilliseconds > 0 &&
            math.isfinite(InteractiveBudgetMilliseconds) && math.isfinite(CrossLineZ) &&
            math.all(math.isfinite(LeftExit) & math.isfinite(RightExit)) && LeftExit.x < RightExit.x &&
            math.abs(goal.y - CrossLineZ) > 0.5f;
    }

    [WorldSystemFilter(WorldSystemFilterFlags.LocalSimulation)]
    [UpdateBefore(typeof(UnitMovementSystem))]
    internal partial class UnitMoveCommandSystem : SystemBase
    {
        private const int EstimateCapacity = 100;
        private const int ConcurrentEstimates = 2;
        private const float DiagnosticBudgetMaximum = 2000f;
        private EntityQuery _recipients, _battle;
        private readonly System.Collections.Generic.List<Entity> _ordered = new();
        private Entity _focus;
        private bool _combatOrder;
        internal bool CombatActive => !_battle.IsEmptyIgnoreFilter;
        private bool MissionLocked => CombatActive &&
            EntityManager.HasComponent<MissionProgress>(_battle.GetSingletonEntity()) &&
            EntityManager.GetComponentData<MissionProgress>(_battle.GetSingletonEntity()).Phase!=MissionPhase.Active;
        private FormationNavigationHints _hints, _analysisHints;
        private NativeReference<RectangularFormation> _preparedFormation;
        private NativeArray<int> _mapping;
        private NativeArray<int> _regions;
        private long _regionGeneration = -1;
        private EntityQuery _squads;
        private readonly NavigationRequestToken[] _estimates = new NavigationRequestToken[EstimateCapacity];
        private readonly int[] _sides = new int[EstimateCapacity];
        private readonly int[] _members = new int[EstimateCapacity];
        private readonly int[] _slots = new int[EstimateCapacity];
        private bool _preparing, _captured, _estimateFailed;
        private int _submitted, _completed;
        private long _analysisGeneration, _received;
        private ulong _analysisCommand;
        private uint _analysisMode, _analysisReset;
        internal int LastEstimateSubmitted { get; private set; }
        internal int LastEstimateCompleted { get; private set; }
        internal double LastEstimateSchedulerMilliseconds { get; private set; }
        internal double LastEstimateCollectionMilliseconds { get; private set; }
        internal double LastMappingMilliseconds { get; private set; }
        internal double LastAnalysisMainThreadMilliseconds { get; private set; }
        internal bool LastFormationRemapped { get; private set; }
        internal bool LastFormationBudgetExpired { get; private set; }
        internal int FormationBudgetTimeouts { get; private set; }
        internal int FormationFallbacks { get; private set; }
        internal bool PreparingFormation => _preparing;
        internal float FormationAnalysisLine => _analysisHints.CrossLineZ;
        internal bool IsFormationExit(float x) => math.min(math.abs(x - _analysisHints.LeftExit.x),
            math.abs(x - _analysisHints.RightExit.x)) <= 4f;
        internal void AddFormationSchedulerCost(long ticks) => LastEstimateSchedulerMilliseconds += ticks * 1000d / Stopwatch.Frequency;
        internal void AddFormationCollectionCost(long start) => LastEstimateCollectionMilliseconds += Milliseconds(start);
        internal float FormationAnalysisSplitX => (_analysisHints.LeftExit.x + _analysisHints.RightExit.x) * .5f;

        internal void ConfigureFormation(FormationNavigationHints hints) => _hints = hints;
        private NativeList<FormationSlotAssignment.Unit> _units;
        private JobHandle _bufferDependency;
        private float3 _click;
        private bool _hasHeightHint;
        private ulong _command;
        private float _spacing;
        private bool _hasCommand;

        protected override void OnCreate()
        {
            _battle = GetEntityQuery(ComponentType.ReadOnly<PulseEvent>());
            _recipients = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<UnitTag, UnitSelected, UnitId, LocalTransform>()
                .WithPresentRW<UnitMoveTarget>().Build(this);
            _units = new NativeList<FormationSlotAssignment.Unit>(1024, Allocator.Persistent);
            _preparedFormation = new NativeReference<RectangularFormation>(Allocator.Persistent);
            _regions = new NativeArray<int>(1, Allocator.Persistent);
            _squads = GetEntityQuery(ComponentType.ReadOnly<SquadNavigation>());
            _mapping = new NativeArray<int>(EstimateCapacity, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            _bufferDependency.Complete();
            _units.Dispose();
            _preparedFormation.Dispose();
            _mapping.Dispose();
            _regions.Dispose();
        }

        internal bool HasRecipients => !_recipients.IsEmpty;

        internal void IssueMove(float2 destination, float spacing = RectangularFormation.DefaultSpacing)
        {
            QueueMove(new float3(destination.x, 0f, destination.y), spacing, false);
        }

        internal void IssueMove(float3 click, float spacing) => QueueMove(click, spacing, true);

        internal void Focus(Entity target, float spacing)
        {
            var em = EntityManager;
            if (!CombatActive || MissionLocked || !HasRecipients || !em.HasComponent<Combatant>(target) ||
                !em.GetComponentData<Combatant>(target).Hostile) return;
            QueueMove(em.GetComponentData<LocalTransform>(target).Position, spacing, true);
            _focus = target;
        }

        private void QueueMove(float3 click, float spacing, bool hasHeightHint)
        {
            if (MissionLocked) return;
            _focus = Entity.Null;
            _combatOrder = CombatActive;
            if (_combatOrder)
            {
                // Capture command ownership before a subsequent selection change.
                _ordered.Clear();
                using var selected = _recipients.ToEntityArray(Allocator.Temp);
                foreach (var e in selected) _ordered.Add(e);
            }
            _click = click;
            _hasHeightHint = hasHeightHint;
            _command = checked(_command + 1);
            _spacing = spacing;
            _hasCommand = true;
            _received = Stopwatch.GetTimestamp();
        }

        internal void CancelPending()
        {
            _hasCommand = false;
            CancelAnalysis(World.GetExistingSystemManaged<UnitNavigationSystem>());
        }

        private uint ResetGeneration => World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0;

        internal bool AcceptsFormationResult(int index, NavigationRequestToken token) =>
            _preparing && _analysisCommand == _command && index >= 0 && index < _submitted &&
            _estimates[index].Equals(token) && ResetGeneration == _analysisReset &&
            World.GetExistingSystemManaged<UnitNavigationSystem>() is { NavigationEnabled: true, GridReady: true } nav &&
            nav.ModeVersion == _analysisMode && nav.Generation == _analysisGeneration && EntityManager.Exists(_units[index].Entity);

        internal void RecordFormationResult(int index, NavigationRequestToken token, int side)
        {
            if (!AcceptsFormationResult(index, token)) return;
            _estimates[index] = default;
            _sides[index] = side;
            _estimateFailed |= side == 0;
            _completed++;
        }

        private void CancelAnalysis(UnitNavigationSystem navigation)
        {
            if (!_preparing) return;
            for (int i = 0; i < _submitted; i++)
                if (_estimates[i].Id != 0) navigation?.CancelFormationEstimate(_estimates[i]);
            _preparing = false;
        }

        private static double Milliseconds(long since) =>
            (Stopwatch.GetTimestamp() - since) * 1000d / Stopwatch.Frequency;

        protected override void OnUpdate()
        {
            if (!_hasCommand && !_preparing) return;
            var navigation = World.GetExistingSystemManaged<UnitNavigationSystem>();
            if (!_hasCommand)
            {
                AdvanceAnalysis(navigation);
                return;
            }

            CancelAnalysis(navigation);
            _hasCommand = false;
            LastFormationRemapped = LastFormationBudgetExpired = false;
            LastEstimateSubmitted = LastEstimateCompleted = 0;
            LastAnalysisMainThreadMilliseconds = LastEstimateCollectionMilliseconds = LastEstimateSchedulerMilliseconds = 0;
            if (_combatOrder)
            {
                _bufferDependency.Complete();
                _units.Clear();
                var combat = World.GetExistingSystemManaged<DroneCombatSystem>();
                Entity left = Entity.Null;
                int aircraft = 0;
                foreach (var e in _ordered)
                {
                    if (!EntityManager.HasComponent<GunshipFlight>(e)) continue;
                    aircraft++;
                    if (left==Entity.Null || EntityManager.GetComponentData<LocalTransform>(e).Position.x <
                        EntityManager.GetComponentData<LocalTransform>(left).Position.x) left=e;
                }
                foreach (var e in _ordered)
                {
                    if (EntityManager.HasComponent<GunshipFlight>(e))
                    {
                        combat.OrderAircraft(e,_focus,_click.xz,aircraft==1 ? 0 : e==left ? -1.65f : 1.65f);
                        continue;
                    }
                    if (EntityManager.HasComponent<TitanWalker>(e))
                    {
                        combat.OrderTitan(e,_focus,_click.xz,_ordered.Count>1);
                        continue;
                    }
                    if (!combat.SetOrder(e, _focus)) continue;
                    _units.Add(new FormationSlotAssignment.Unit
                    {
                        Entity = e, Id = EntityManager.GetComponentData<UnitId>(e).Value,
                        Position = EntityManager.GetComponentData<LocalTransform>(e).Position.xz
                    });
                }
                _ordered.Clear();
                _focus = Entity.Null;
                if (_units.Length > 0)
                    ScheduleAssignment(Dependency, navigation?.ModeVersion ?? 0, false, false, false);
                return;
            }
            bool prepare = navigation is { NavigationEnabled: true, GridReady: true } &&
                _hints.Applies(_click.xz) && _recipients.CalculateEntityCount() is > 1 and <= EstimateCapacity;
            var cleared = new ClearUnitsJob { Units = _units }
                .Schedule(JobHandle.CombineDependencies(Dependency, _bufferDependency));
            // Serial chunk gathering allows the native list to grow on demand without a main-thread count or sync.
            var gathered = new GatherSelectedUnitsJob
            {
                Units = _units,
                Entities = GetEntityTypeHandle(),
                Ids = GetComponentTypeHandle<UnitId>(true),
                Transforms = GetComponentTypeHandle<LocalTransform>(true)
            }.Schedule(_recipients, cleared);
            if (prepare)
            {
                _analysisCommand = _command;
                _analysisMode = navigation.ModeVersion;
                _analysisGeneration = navigation.Generation;
                _analysisReset = ResetGeneration;
                _analysisHints = _hints;
                _submitted = _completed = 0;
                _estimateFailed = _captured = false;
                _preparing = true;
            }
            ScheduleAssignment(gathered, navigation?.ModeVersion ?? 0, prepare, false, false);
            if (!prepare) LastMappingMilliseconds = Milliseconds(_received);
        }

        private SquadDestinations DestinationMap()
        {
            var navigation = World.GetExistingSystemManaged<UnitNavigationSystem>();
            var map = new SquadDestinations { Regions = _regions };
            if (_squads.IsEmptyIgnoreFilter || navigation is not { NavigationEnabled: true, GridReady: true, FlowEnabled: false })
                return map;
            var grid = navigation.RecoveryGrid;
            int cells = grid.Size.x * grid.Size.y;
            if (cells > SquadDestinations.MaxCells) return map;
            if (_regionGeneration != grid.Generation)
            {
                _bufferDependency.Complete();
                _regions.Dispose();
                _regions = new NativeArray<int>(cells, Allocator.Persistent);
                SquadDestinations.Label(grid, _regions);
                _regionGeneration = grid.Generation;
            }
            map.Regions = _regions;
            map.CellSize = grid.CellSize;
            map.Size = grid.Size;
            map.Origin = grid.Origin;
            map.Diameter = 2f * (World.GetExistingSystemManaged<UnitMovementSystem>()?.CollisionRadius ??
                LocalAvoidanceSettings.Default.CollisionRadius);
            return map;
        }

        private void ScheduleAssignment(JobHandle input, uint mode, bool prepare, bool prepared, bool remap)
        {
            _bufferDependency = new AssignSlotsJob
            {
                Units = _units,
                Formation = _preparedFormation,
                Mapping = _mapping,
                Destinations = DestinationMap(),
                PrepareOnly = prepare,
                Prepared = prepared,
                Remap = remap,
                Targets = GetComponentLookup<UnitMoveTarget>(),
                Progress = GetComponentLookup<UnitMovementProgress>(),
                Arrival = GetComponentLookup<UnitArrivalState>(),
                Navigation = GetComponentLookup<UnitNavigationState>(),
                Squad = GetComponentLookup<SquadNavigation>(true),
                NavigationMode = mode,
                Click = _click,
                HasHeightHint = _hasHeightHint,
                Command = _command,
                Spacing = _spacing
            }.Schedule(input);
            Dependency = _bufferDependency;
        }

        private void AdvanceAnalysis(UnitNavigationSystem navigation)
        {
            if (navigation is not { NavigationEnabled: true, GridReady: true } ||
                navigation.ModeVersion != _analysisMode || navigation.Generation != _analysisGeneration ||
                ResetGeneration != _analysisReset || _analysisCommand != _command)
            {
                CancelAnalysis(navigation);
                return;
            }
            if (!_bufferDependency.IsCompleted) return;
            long start = Stopwatch.GetTimestamp();
            _bufferDependency.Complete();
            var formation = _preparedFormation.Value;
            if (!_captured)
            {
                _captured = true;
                _estimateFailed = _units.Length is < 2 or > EstimateCapacity;
                for (int i = 0; i < _units.Length && !_estimateFailed; i++)
                {
                    float line = _analysisHints.CrossLineZ;
                    _estimateFailed = (_units[i].Position.y >= line) == (formation.GetSlot(i).y >= line) ||
                        !navigation.TryFormationCells(_units[i].Position, formation.GetSlot(i), out _, out _);
                }
            }
            for (int i = 0; i < _units.Length && !_estimateFailed; i++)
                _estimateFailed = !EntityManager.Exists(_units[i].Entity);

            bool expired = Milliseconds(_received) >= math.min(_analysisHints.InteractiveBudgetMilliseconds, DiagnosticBudgetMaximum);
            if (_estimateFailed || expired || _completed == _units.Length)
            {
                bool remap = !_estimateFailed && !expired && _completed == _units.Length;
                if (remap) Reassign(formation);
                else
                {
                    FormationFallbacks++;
                    LastFormationBudgetExpired = expired;
                    if (expired) FormationBudgetTimeouts++;
                }
                LastFormationRemapped = remap;
                LastEstimateSubmitted = _submitted;
                LastEstimateCompleted = _completed;
                LastMappingMilliseconds = Milliseconds(_received);
                CancelAnalysis(navigation);
                ScheduleAssignment(Dependency, _analysisMode, false, true, remap);
            }
            else
            {
                while (_submitted < _units.Length && _submitted - _completed < ConcurrentEstimates)
                {
                    int i = _submitted;
                    if (!navigation.TryFormationCells(_units[i].Position, formation.GetSlot(i), out var from, out var to))
                    {
                        _estimateFailed = true;
                        break;
                    }
                    if (!navigation.TryEstimateFormation(i, from, to, out _estimates[i])) break;
                    _submitted++;
                }
            }
            LastAnalysisMainThreadMilliseconds += Milliseconds(start);
        }

        private void Reassign(RectangularFormation formation)
        {
            for (int side = -1; side <= 1; side += 2)
            {
                float2 exit = side < 0 ? _analysisHints.LeftExit : _analysisHints.RightExit;
                int count = 0;
                for (int i = 0; i < _units.Length; i++)
                {
                    if (_sides[i] != side) continue;
                    int member = count;
                    float distance = math.distancesq(_units[i].Position, exit);
                    while (member > 0)
                    {
                        int previous = _members[member - 1];
                        float previousDistance = math.distancesq(_units[previous].Position, exit);
                        if (previousDistance < distance || previousDistance == distance && _units[previous].Id <= _units[i].Id)
                            break;
                        _members[member--] = previous;
                    }
                    _members[member] = i;
                    int slot = count;
                    float depth = math.distancesq(formation.GetSlot(i), exit);
                    while (slot > 0 && math.distancesq(formation.GetSlot(_slots[slot - 1]), exit) < depth)
                    {
                        _slots[slot] = _slots[slot - 1];
                        slot--;
                    }
                    _slots[slot] = i;
                    count++;
                }
                for (int i = 0; i < count; i++) _mapping[_members[i]] = _slots[i];
            }
        }

        [BurstCompile]
        private struct ClearUnitsJob : IJob
        {
            public NativeList<FormationSlotAssignment.Unit> Units;

            public void Execute() => Units.Clear();
        }

        [BurstCompile]
        private struct GatherSelectedUnitsJob : IJobChunk
        {
            public NativeList<FormationSlotAssignment.Unit> Units;
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<UnitId> Ids;
            [ReadOnly] public ComponentTypeHandle<LocalTransform> Transforms;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var ids = chunk.GetNativeArray(ref Ids);
                var transforms = chunk.GetNativeArray(ref Transforms);
                var recipients = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (recipients.NextEntityIndex(out int index))
                {
                    Units.Add(new FormationSlotAssignment.Unit
                    {
                        Entity = entities[index],
                        Id = ids[index].Value,
                        Position = transforms[index].Position.xz
                    });
                }
            }
        }

        [BurstCompile]
        private struct AssignSlotsJob : IJob
        {
            public NativeList<FormationSlotAssignment.Unit> Units;
            public NativeReference<RectangularFormation> Formation;
            [ReadOnly] public NativeArray<int> Mapping;
            [ReadOnly] public SquadDestinations Destinations;
            public bool PrepareOnly, Prepared, Remap;
            public ComponentLookup<UnitMoveTarget> Targets;
            public ComponentLookup<UnitMovementProgress> Progress;
            public ComponentLookup<UnitArrivalState> Arrival;
            public ComponentLookup<UnitNavigationState> Navigation;
            [ReadOnly] public ComponentLookup<SquadNavigation> Squad;
            public uint NavigationMode;
            public float3 Click;
            public bool HasHeightHint;
            public ulong Command;
            public float Spacing;

            public void Execute()
            {
                if (Units.Length == 0)
                    return;

                var units = Units.AsArray();
                var formation = Prepared ? Formation.Value : FormationSlotAssignment.Sort(units, Click.xz, Spacing);
                if (PrepareOnly)
                {
                    Formation.Value = formation;
                    for (int i = 0; i < units.Length; i++)
                        Targets.SetComponentEnabled(units[i].Entity, false);
                    return;
                }
                // Never shift only part of a mixed selection.
                int squadCount = units.Length;
                for (int i = 0; i < units.Length; i++)
                    if (!Squad.HasComponent(units[i].Entity))
                    {
                        squadCount = 0;
                        break;
                    }
                float spacing = math.isfinite(Spacing) ? math.max(Spacing, RectangularFormation.MinimumSpacing) :
                    RectangularFormation.DefaultSpacing;
                var delays = new FixedList512Bytes<float>();
                var slots = new FixedList512Bytes<float2>();
                var kinds = new FixedList128Bytes<DestinationKind>();
                bool resolve = squadCount is > 1 and <= SquadDestinations.MaxUnits && Destinations.CellSize > 0;
                if (resolve)
                {
                    for (int i = 0; i < units.Length; i++)
                    {
                        slots.Add(formation.GetSlot(Remap ? Mapping[i] : i));
                        kinds.Add(DestinationKind.Preferred);
                        delays.Add(0);
                    }
                    Destinations.Resolve(units, Click.xz, spacing, ref slots, ref kinds);
                    Destinations.Order(units, Click.xz, formation, ref slots, kinds, ref delays);
                }
                for (int i = 0; i < units.Length; i++)
                {
                    Entity entity = units[i].Entity;
                    if (!Targets.HasComponent(entity)) continue;
                    float2 preferred = formation.GetSlot(Remap ? Mapping[i] : i);
                    float2 slot = resolve ? slots[i] : preferred;
                    Targets[entity] = new UnitMoveTarget { DestinationXZ = slot };
                    Targets.SetComponentEnabled(entity, true);
                    if (Navigation.TryGetComponent(entity, out var navigation))
                        Navigation[entity] = new UnitNavigationState
                        {
                            Command = Command,
                            CommandClick = Click,
                            HasHeightHint = HasHeightHint,
                            FormationForward = formation.Forward,
                            FormationSpacing = spacing,
                            FormationCount = squadCount,
                            PreferredSlot = preferred,
                            DepartureDelay = resolve ? delays[i] : 0,
                            Assignment = resolve ? kinds[i] : DestinationKind.Preferred,
                            ModeVersion = NavigationMode,
                            TargetVersion = navigation.TargetVersion
                        };
                    if (Arrival.TryGetComponent(entity, out var arrival))
                    {
                        uint next = arrival.CommandVersion + 1;
                        Arrival[entity] = new UnitArrivalState
                        {
                            OriginalSlot = slot,
                            FormationForward = formation.Forward,
                            Spacing = spacing,
                            CommandVersion = next == 0 ? 1 : next
                        };
                    }
                    if (Progress.TryGetComponent(entity, out var progress))
                    {
                        progress.CommandVersion++;
                        progress.Reset(progress.Epoch);
                        Progress[entity] = progress;
                    }
                }
            }
        }
    }
}
