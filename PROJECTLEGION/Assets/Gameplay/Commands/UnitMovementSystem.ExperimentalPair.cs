using ProjectLegion.Benchmarks.Orca;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay
{
    internal partial class UnitMovementSystem
    {
        internal enum PairOutcome : byte
        {
            Off, IncompleteLegacy, ExcludedLegacy, AbortedIncomplete, AbortedOwner, MissingHistory,
            KnownCorrectedHistory, ExternalDiscontinuity, StaleObservation,
            SolverRejected, Infeasible, Stale, Unsafe, Applied
        }

        internal enum PairVelocitySource : byte { Unavailable, Seed, Observed, ObservedRoundedAtSpeedLimit }

        internal struct PairObservation
        {
            internal PairOutcome Outcome;
            internal ulong Epoch;
            internal bool Solved;
            internal uint CommandA, CommandB, TargetA, TargetB;
            internal bool PositionMismatch;
            internal PairVelocitySource VelocitySourceA, VelocitySourceB;
            internal float2 PreferredA, PreferredB, VelocityA, VelocityB, ObservedA, ObservedB;
            internal float2 StartA, StartB, ResolvedA, ResolvedB, CandidateA, CandidateB, AppliedA, AppliedB;
            internal double Minimum;
            internal bool HasApplyFrame;
            internal ulong ObservedEpoch;
            internal OrcaSolveStatus SolverStatusA, SolverStatusB;
            internal string SolverStatuses => $"{SolverStatusA}/{SolverStatusB}";
            internal float2 PostApplyA, PostApplyB, PostOverlapA, PostOverlapB;
            internal float2 CorrectionA, CorrectionB, NetVelocityA, NetVelocityB, ApplyVelocityA, ApplyVelocityB;
            internal float2 HistoryStepA, HistoryStepB;
        }

        private struct PairState
        {
            internal bool HasVelocity, HasPosition;
            internal float2 PositionA, PositionB, VelocityA, VelocityB;
            internal float2 PreviousStartA, PreviousStartB;
            internal float2 PreviousStepA, PreviousStepB;
            internal float PreviousDelta;
            internal ulong PreviousEpoch;
            internal PairObservation Observation;
        }

        private Entity _pairA, _pairB;
        private ulong _pairEpoch;
        private bool _invalidatePairSnapshot;
        private bool _pairAllowLegacy;
        private bool _pairHistoryGap;
        private bool _pairObserveOverlap;
        private JobHandle _pairObservationUse;
        private uint _pairSpawnGeneration;
        private EntityQuery _experimentalOccupants;
        private NativeReference<PairState> _pairState;
        private NativeArray<OrcaAgentInput> _pairNeighbor;
        private NativeArray<OrcaConstraint> _pairConstraint;

        // Explicit controlled-world opt-in. Only the first eligible tick may use the supplied velocities.
        internal void ConfigureExperimentalPair(Entity a, Entity b, float2 velocityA, float2 velocityB, bool hasVelocity,
            bool allowLegacyFallback = true, bool observeOverlap = false)
        {
            if (_pairState.IsCreated || _groupMembers.IsCreated || a == Entity.Null || b == Entity.Null || a == b)
                throw new System.InvalidOperationException("Configure one experimental pair per World.");
            _pairA = a;
            _pairB = b;
            _pairAllowLegacy = allowLegacyFallback;
            _pairObserveOverlap = observeOverlap;
            _pairSpawnGeneration = World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0;
            _experimentalOccupants = GetEntityQuery(ComponentType.ReadOnly<UnitTag>());
            _pairState = new NativeReference<PairState>(Allocator.Persistent);
            _pairState.Value = new PairState { HasVelocity = hasVelocity, VelocityA = velocityA, VelocityB = velocityB };
            _pairNeighbor = new NativeArray<OrcaAgentInput>(1, Allocator.Persistent);
            _pairConstraint = new NativeArray<OrcaConstraint>(1, Allocator.Persistent);
        }

        internal void InvalidateNextExperimentalSnapshot() => _invalidatePairSnapshot = true;
        // Read only after the owning Movement dependency has completed.
        internal PairObservation ExperimentalPairObservation => _pairState.IsCreated ? _pairState.Value.Observation : default;

        private void DisposeExperimentalPair()
        {
            if (!_pairState.IsCreated) return;
            _pairObservationUse.Complete(); // Dispose only.
            _pairState.Dispose();
            _pairNeighbor.Dispose();
            _pairConstraint.Dispose();
        }

        private JobHandle ScheduleExperimentalPair(MoveUnitsJob legacy, UnitSpatialGridSystem.Snapshot snapshot,
            bool hasGrid, JobHandle input)
        {
            ulong epoch = ++_pairEpoch;
            ulong applyEpoch = _invalidatePairSnapshot ? epoch + 1 : epoch;
            _invalidatePairSnapshot = false;
            // Count stationary occupants too. With any third UnitTag, this profile cannot certify completeness.
            int occupants = _experimentalOccupants.CalculateEntityCount();
            var pair = new SolveAndApplyPair
            {
                A = _pairA, B = _pairB, SnapshotEpoch = epoch, ApplyEpoch = applyEpoch, Occupants = occupants,
                AllowLegacy = _pairAllowLegacy,
                HistoryGap = _pairHistoryGap, RequireOverlapObservation = _pairObserveOverlap,
                SpawnGenerationMatches = (World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0) == _pairSpawnGeneration,
                GridGeneration = World.GetExistingSystemManaged<UnitNavigationSystem>()?.Generation ?? 0,
                Grid = legacy.Grid, HasGrid = hasGrid, NavigationEnabled = legacy.NavigationEnabled,
                DeltaTime = legacy.DeltaTime, Diameter = legacy.Diameter,
                Tags = GetComponentLookup<UnitTag>(true), Ids = GetComponentLookup<UnitId>(true),
                Stats = GetComponentLookup<UnitStats>(true), Targets = GetComponentLookup<UnitMoveTarget>(true),
                Navigation = GetComponentLookup<UnitNavigationState>(true), Progress = GetComponentLookup<UnitMovementProgress>(true),
                Arrival = GetComponentLookup<UnitArrivalState>(true), Transforms = GetComponentLookup<LocalTransform>(),
                State = _pairState, Neighbor = _pairNeighbor, Scratch = _pairConstraint
            }.Schedule(JobHandle.CombineDependencies(hasGrid ? JobHandle.CombineDependencies(input, snapshot.Build) : input,
                _pairObservationUse));
            _pairHistoryGap = false;
            return new LegacyOutsidePairJob { Legacy = legacy, State = _pairState }.ScheduleParallel(_movingUnits, pair);
        }

        internal JobHandle ScheduleExperimentalOverlapObservation(ComponentLookup<LocalTransform> transforms, JobHandle input)
        {
            if (!_pairState.IsCreated || !_pairObserveOverlap) return input;
            _pairObservationUse = new ObservePairOverlap
            {
                A = _pairA, B = _pairB, Epoch = _pairEpoch, Transforms = transforms, State = _pairState
            }.Schedule(JobHandle.CombineDependencies(input, Dependency));
            return _pairObservationUse;
        }

        // Takes the post-constraint, rounded endpoints that Apply would actually write.
        internal static bool ValidateExperimentalPairSeparation(float2 startA, float2 startB, float2 endA,
            float2 endB, float diameter, out double minimum)
        {
            double2 p = (double2)startB - startA;
            double2 displacement = (double2)endB - endA - p;
            minimum = math.sqrt(OrcaSolver.MinimumSeparationSquared(p, -displacement, 1));
            const double integrationTolerance = 2e-5;
            return math.isfinite(minimum) && minimum + integrationTolerance >= diameter;
        }

        // Accept only the exact float endpoint of a recorded legal execution step. That
        // replay bounds the positional error to the rounding of start + step, even far
        // from the origin. There is no distance allowance for an unexplained position.
        internal static bool TryExperimentalPredictionVelocity(float2 start, float2 endpoint, float2 current,
            float2 executedStep, float dt, float maxSpeed, out float2 observed, out float2 prediction,
            out PairVelocitySource source)
        {
            observed = prediction = default;
            source = PairVelocitySource.Unavailable;
            if (!(dt > 0) || !math.isfinite(dt) || !(maxSpeed >= 0) || !math.isfinite(maxSpeed) ||
                !math.all(math.isfinite(start) & math.isfinite(endpoint) & math.isfinite(current) & math.isfinite(executedStep)))
                return false;
            observed = (current - start) / dt;
            if (!endpoint.Equals(current) || !(start + executedStep).Equals(endpoint))
                return false;
            float2 executed = executedStep / dt;
            double limit = maxSpeed + OrcaSolver.VelocityTolerance(maxSpeed);
            if (!math.all(math.isfinite(observed) & math.isfinite(executed)) || math.length((double2)executed) > limit)
                return false;
            bool roundedAtLimit = math.length((double2)observed) > limit;
            prediction = roundedAtLimit ? executed : observed;
            source = roundedAtLimit ? PairVelocitySource.ObservedRoundedAtSpeedLimit : PairVelocitySource.Observed;
            return true;
        }

        [BurstCompile]
        private struct ObservePairOverlap : IJob
        {
            internal Entity A, B;
            internal ulong Epoch;
            [ReadOnly] internal ComponentLookup<LocalTransform> Transforms;
            internal NativeReference<PairState> State;

            public void Execute()
            {
                var state = State.Value;
                ref var result = ref state.Observation;
                if (!result.HasApplyFrame || result.Epoch != Epoch ||
                    !Transforms.TryGetComponent(A, out var a) || !Transforms.TryGetComponent(B, out var b))
                    return;
                result.ObservedEpoch = Epoch;
                result.PostOverlapA = a.Position.xz;
                result.PostOverlapB = b.Position.xz;
                result.CorrectionA = a.Position.xz - result.PostApplyA;
                result.CorrectionB = b.Position.xz - result.PostApplyB;
                result.NetVelocityA = (a.Position.xz - result.StartA) / state.PreviousDelta;
                result.NetVelocityB = (b.Position.xz - result.StartB) / state.PreviousDelta;
                result.ApplyVelocityA = result.AppliedA / state.PreviousDelta;
                result.ApplyVelocityB = result.AppliedB / state.PreviousDelta;
                State.Value = state;
            }
        }

        [BurstCompile]
        private struct LegacyOutsidePairJob : IJobChunk
        {
            internal MoveUnitsJob Legacy;
            [ReadOnly] internal NativeReference<PairState> State;

            public void Execute(in ArchetypeChunk chunk, int index, bool useEnabledMask, in v128 enabledMask)
            {
                var result = State.Value.Observation.Outcome;
                if (result is PairOutcome.ExcludedLegacy or PairOutcome.IncompleteLegacy)
                    Legacy.Execute(chunk, index, useEnabledMask, enabledMask);
            }
        }

        [BurstCompile]
        private struct SolveAndApplyPair : IJob
        {
            internal Entity A, B;
            internal ulong SnapshotEpoch, ApplyEpoch;
            internal int Occupants;
            internal float DeltaTime, Diameter;
            internal bool NavigationEnabled, HasGrid, AllowLegacy, SpawnGenerationMatches, HistoryGap, RequireOverlapObservation;
            internal long GridGeneration;
            [ReadOnly] internal SpatialGrid Grid;
            [ReadOnly] internal ComponentLookup<UnitTag> Tags;
            [ReadOnly] internal ComponentLookup<UnitId> Ids;
            [ReadOnly] internal ComponentLookup<UnitStats> Stats;
            [ReadOnly] internal ComponentLookup<UnitMoveTarget> Targets;
            [ReadOnly] internal ComponentLookup<UnitNavigationState> Navigation;
            [ReadOnly] internal ComponentLookup<UnitMovementProgress> Progress;
            [ReadOnly] internal ComponentLookup<UnitArrivalState> Arrival;
            internal ComponentLookup<LocalTransform> Transforms;
            internal NativeReference<PairState> State;
            internal NativeArray<OrcaAgentInput> Neighbor;
            internal NativeArray<OrcaConstraint> Scratch;

            public void Execute()
            {
                var state = State.Value;
                var previous = state.Observation;
                if (HistoryGap) state.HasVelocity = false;
                state.Observation = new PairObservation { Epoch = SnapshotEpoch, Minimum = double.NaN };
                state.Observation.Outcome = Evaluate(ref state, previous);
                if (state.Observation.Outcome is PairOutcome.ExcludedLegacy or PairOutcome.IncompleteLegacy or
                    PairOutcome.AbortedIncomplete or PairOutcome.MissingHistory or PairOutcome.StaleObservation or
                    PairOutcome.KnownCorrectedHistory or PairOutcome.ExternalDiscontinuity)
                    state.HasVelocity = false;
                else if (state.Observation.Outcome == PairOutcome.AbortedOwner)
                {
                    // A command may temporarily stop Following. A no-write tick can advance
                    // known history only if neither position was externally changed.
                    if (state.HasPosition && Transforms.TryGetComponent(A, out var a) &&
                        Transforms.TryGetComponent(B, out var b) && state.PositionA.Equals(a.Position.xz) &&
                        state.PositionB.Equals(b.Position.xz))
                        SaveHistory(ref state, state.PositionA, state.PositionB, state.PositionA, state.PositionB,
                            float2.zero, float2.zero);
                    else state.HasVelocity = false;
                }
                else if (state.Observation.Outcome is PairOutcome.Stale or PairOutcome.Unsafe or
                    PairOutcome.SolverRejected or PairOutcome.Infeasible)
                {
                    var a = state.Observation.StartA;
                    var b = state.Observation.StartB;
                    SaveHistory(ref state, a, b, a, b, float2.zero, float2.zero);
                }
                if (state.Observation.HasApplyFrame) state.PreviousDelta = DeltaTime;
                State.Value = state;
            }

            private PairOutcome Evaluate(ref PairState state, PairObservation previous)
            {
                if (Occupants != 2 || !SpawnGenerationMatches || !Tags.HasComponent(A) || !Tags.HasComponent(B))
                    return AllowLegacy ? PairOutcome.IncompleteLegacy : PairOutcome.AbortedIncomplete;
                ref var evidence = ref state.Observation;
                if (!TryIntent(A, state.VelocityA, out var a, out var transformA, out var constraintA,
                        out evidence.CommandA, out evidence.TargetA) ||
                    !TryIntent(B, state.VelocityB, out var b, out var transformB, out var constraintB,
                        out evidence.CommandB, out evidence.TargetB) || a.Id == b.Id)
                    return AllowLegacy ? PairOutcome.ExcludedLegacy : PairOutcome.AbortedOwner;

                evidence.StartA = a.Position;
                evidence.StartB = b.Position;
                evidence.PostApplyA = a.Position;
                evidence.PostApplyB = b.Position;
                evidence.HasApplyFrame = true;
                evidence.PreferredA = a.PreferredVelocity;
                evidence.PreferredB = b.PreferredVelocity;
                evidence.PositionMismatch = state.HasPosition &&
                    (!state.PositionA.Equals(a.Position) || !state.PositionB.Equals(b.Position));
                if (RequireOverlapObservation && previous.HasApplyFrame)
                {
                    if (previous.ObservedEpoch == 0 || previous.ObservedEpoch + 1 != SnapshotEpoch)
                        return PairOutcome.StaleObservation;
                    if (!previous.PostOverlapA.Equals(a.Position) || !previous.PostOverlapB.Equals(b.Position))
                        return PairOutcome.ExternalDiscontinuity;
                    if (math.any(previous.CorrectionA != float2.zero) || math.any(previous.CorrectionB != float2.zero))
                        return PairOutcome.KnownCorrectedHistory;
                }
                if (!state.HasVelocity || evidence.PositionMismatch)
                    return PairOutcome.MissingHistory;
                if (state.HasPosition)
                {
                    if (state.PreviousEpoch + 1 != SnapshotEpoch)
                        return PairOutcome.StaleObservation;
                    evidence.HistoryStepA = state.PreviousStepA;
                    evidence.HistoryStepB = state.PreviousStepB;
                    bool validA = TryExperimentalPredictionVelocity(state.PreviousStartA, state.PositionA, a.Position,
                        state.PreviousStepA, state.PreviousDelta, a.MaxSpeed, out evidence.ObservedA, out a.Velocity,
                        out evidence.VelocitySourceA);
                    bool validB = TryExperimentalPredictionVelocity(state.PreviousStartB, state.PositionB, b.Position,
                        state.PreviousStepB, state.PreviousDelta, b.MaxSpeed, out evidence.ObservedB, out b.Velocity,
                        out evidence.VelocitySourceB);
                    if (!validA || !validB)
                        return PairOutcome.MissingHistory;
                }
                else evidence.VelocitySourceA = evidence.VelocitySourceB = PairVelocitySource.Seed;
                evidence.VelocityA = a.Velocity;
                evidence.VelocityB = b.Velocity;
                var settings = new OrcaSolveSettings
                {
                    Epoch = SnapshotEpoch, DeltaTime = DeltaTime, TimeHorizon = 2,
                    CompleteNeighborhood = true, ConstraintBudget = 1
                };
                Neighbor[0] = b;
                var first = OrcaSolver.Solve(a, Neighbor.AsReadOnly(), settings, Scratch);
                Neighbor[0] = a;
                var second = OrcaSolver.Solve(b, Neighbor.AsReadOnly(), settings, Scratch);
                evidence.SolverStatusA = first.Status;
                evidence.SolverStatusB = second.Status;
                if (first.Status == OrcaSolveStatus.Infeasible || second.Status == OrcaSolveStatus.Infeasible)
                    return PairOutcome.Infeasible;
                if (first.Status != OrcaSolveStatus.Solved || second.Status != OrcaSolveStatus.Solved)
                    return PairOutcome.SolverRejected;

                evidence.Solved = true;
                evidence.ResolvedA = first.Velocity;
                evidence.ResolvedB = second.Velocity;
                float2 stepA = CandidateStep(A, a.Position, first.Velocity, constraintA);
                float2 stepB = CandidateStep(B, b.Position, second.Velocity, constraintB);
                evidence.CandidateA = stepA;
                evidence.CandidateB = stepB;
                if (SnapshotEpoch != ApplyEpoch) return PairOutcome.Stale;

                float2 endA = a.Position + stepA;
                float2 endB = b.Position + stepB;
                if (!ValidateExperimentalPairSeparation(a.Position, b.Position, endA, endB, Diameter, out evidence.Minimum) ||
                    NavigationEnabled && (!constraintA.Allows(a.Position, endA) || !constraintB.Allows(b.Position, endB)))
                    return PairOutcome.Unsafe;

                // Component lookups and all writes in this serial job share one dependency epoch.
                // Command, owner, target and entity changes cannot interleave between intent and these writes.
                var turn = new MoveUnitsJob { DeltaTime = DeltaTime };
                if (math.any(stepA != float2.zero)) turn.Turn(ref transformA, stepA);
                if (math.any(stepB != float2.zero)) turn.Turn(ref transformB, stepB);
                transformA.Position.xz = endA;
                transformB.Position.xz = endB;
                Transforms[A] = transformA;
                Transforms[B] = transformB;
                evidence.PostApplyA = endA;
                evidence.PostApplyB = endB;
                evidence.AppliedA = endA - a.Position;
                evidence.AppliedB = endB - b.Position;
                // LimitStep may subtract a rounded world endpoint even when it does not
                // change that endpoint. Preserve the legal pre-round step only if it
                // reproduces the actual committed endpoint exactly.
                float2 resolvedStepA = first.Velocity * DeltaTime;
                float2 resolvedStepB = second.Velocity * DeltaTime;
                SaveHistory(ref state, a.Position, b.Position, endA, endB,
                    (a.Position + resolvedStepA).Equals(endA) ? resolvedStepA : stepA,
                    (b.Position + resolvedStepB).Equals(endB) ? resolvedStepB : stepB);
                return PairOutcome.Applied;
            }

            private void SaveHistory(ref PairState state, float2 startA, float2 startB, float2 endA, float2 endB,
                float2 stepA, float2 stepB)
            {
                state.PreviousStartA = startA;
                state.PreviousStartB = startB;
                state.PositionA = endA;
                state.PositionB = endB;
                state.PreviousDelta = DeltaTime;
                state.PreviousEpoch = SnapshotEpoch;
                state.PreviousStepA = stepA;
                state.PreviousStepB = stepB;
                state.VelocityA = stepA / DeltaTime;
                state.VelocityB = stepB / DeltaTime;
                state.HasPosition = true;
            }

            private bool TryIntent(Entity entity, float2 velocity, out OrcaAgentInput input,
                out LocalTransform transform, out NavigationMovementConstraint constraint,
                out uint commandVersion, out uint targetVersion)
            {
                input = default;
                constraint = default;
                commandVersion = targetVersion = 0;
                if (!Transforms.TryGetComponent(entity, out transform) ||
                    !Ids.TryGetComponent(entity, out var id) || !Stats.TryGetComponent(entity, out var stats) ||
                    !Targets.TryGetComponent(entity, out var target) || !Targets.IsComponentEnabled(entity) ||
                    !Arrival.TryGetComponent(entity, out var arrival) || !arrival.HasCommand ||
                    arrival.Status != ArrivalStatus.Approaching || !(stats.MovementSpeed > 0) ||
                    Progress.TryGetComponent(entity, out var progress) && progress.State != UnitMovementState.Moving)
                    return false;

                commandVersion = arrival.CommandVersion;
                float2 destination = target.DestinationXZ;
                if (NavigationEnabled)
                {
                    if (!HasGrid || !Navigation.TryGetComponent(entity, out var nav) || !nav.Active ||
                        nav.Command == 0 || nav.TargetVersion == 0 || nav.Generation != GridGeneration ||
                        nav.Owner != entity || nav.Status != NavigationMoveStatus.Following ||
                        nav.Recovery.OwnsSteering || !nav.Destination.Equals(destination))
                        return false;
                    destination = nav.Steering;
                    targetVersion = nav.TargetVersion;
                    constraint = nav.Constraint;
                }
                float2 offset = destination - transform.Position.xz;
                if (!math.all(math.isfinite(offset)) || math.lengthsq(offset) <= math.square(stats.MovementSpeed * DeltaTime))
                    return false; // Legacy retains waypoint/arrival boundary behavior.
                input = new OrcaAgentInput
                {
                    Id = id.Value, Epoch = SnapshotEpoch, Position = transform.Position.xz, Velocity = velocity,
                    PreferredVelocity = LocalAvoidance.DesiredVelocity(offset, stats.MovementSpeed, DeltaTime),
                    Radius = Diameter * .5f, MaxSpeed = stats.MovementSpeed, Movement = OrcaMovement.Cooperative
                };
                return true;
            }

            private float2 CandidateStep(Entity unit, float2 position, float2 resolved, NavigationMovementConstraint constraint)
            {
                float2 step = resolved * DeltaTime;
                return NavigationEnabled ? constraint.LimitStep(Grid, unit, position, step, Diameter) : step;
            }
        }
    }
}
