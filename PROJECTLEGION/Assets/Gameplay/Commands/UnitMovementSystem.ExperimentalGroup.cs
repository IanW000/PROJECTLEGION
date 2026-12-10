using System;
using ProjectLegion.Benchmarks.Orca;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace ProjectLegion.Gameplay
{
    internal partial class UnitMovementSystem
    {
        internal const int ExperimentalGroupCapacity = 6;
        internal const float ExperimentalGroupHorizon = 2f;

        internal enum GroupOutcome : byte
        {
            Off, Applied, SafeClipped, IncompleteNeighborhood, CapacityExceeded, UnsupportedOwner,
            StaleIdentity, StaleEpoch, MissingHistory, KnownCorrectedHistory, ExternalDiscontinuity,
            InitialOverlap, Infeasible, SolverRejected, UnsafeBatch, AwaitingFreshObservation
        }

        internal enum GroupOwner : byte { Unsupported, Locked, Direct, Following }
        internal enum GroupRecovery : byte { None, Quarantined, AwaitingObservation, Accepted, Rejected, Blocked }

        internal struct GroupSeed
        {
            internal Entity Entity;
            internal float2 Velocity;
            internal bool Locked, HasVelocity;
        }

        internal struct GroupMemberFrame
        {
            internal Entity Entity;
            internal OrcaAgentInput Input;
            internal uint SpawnGeneration, CommandVersion, TargetVersion;
            internal ulong NavigationCommand, RouteVersion, ObservedEpoch;
            internal long GridGeneration, Request;
            internal int RouteSlot, NeighborCount, ConstraintCount;
            internal GroupOwner Owner;
            internal PairVelocitySource VelocitySource;
            internal OrcaSolveStatus SolverStatus;
            internal bool HasPosition, AttemptedSolve, ObservedRestVelocity;
            internal float2 ObservedVelocity, Resolved, Candidate, Applied, PostApply, PostOverlap, Correction, NetVelocity;
        }

        internal struct GroupFrame
        {
            internal GroupOutcome Outcome;
            internal GroupRecovery Recovery;
            internal ulong Epoch;
            internal int Occupants, Writes, PairChecks;
            internal ulong FailureA, FailureB;
            internal double Minimum;
            internal float DeltaTime;
        }

        private struct GroupMember
        {
            internal GroupSeed Seed;
            internal ulong Id, ExecutionEpoch;
            internal float2 ExecutionStart, ExecutionEnd, ExecutionStep;
            internal float ExecutionDelta;
            internal GroupMemberFrame Frame;
        }

        private EntityQuery _groupOccupants;
        private uint _groupSpawnGeneration;
        private ulong _groupEpoch;
        private bool _groupHistoryGap;
        private bool _groupAllowReentry;
        private JobHandle _groupObserverFence;
        private NativeArray<GroupMember> _groupMembers;
        private NativeArray<OrcaAgentInput> _groupNeighbors;
        private NativeArray<OrcaConstraint> _groupScratch;
        private NativeReference<GroupFrame> _groupFrame;

        // Explicitly selects the ENTIRE experimental World. No Legacy fallback in this profile.
        internal void ConfigureExperimentalGroup(GroupSeed[] seeds, bool allowReentry = false)
        {
            if (World.DefaultGameObjectInjectionWorld == World || (World.Flags & WorldFlags.Game) == WorldFlags.Game)
                throw new InvalidOperationException("C2 requires an isolated simulation World.");
            if (_pairState.IsCreated || _groupMembers.IsCreated || seeds == null ||
                seeds.Length < 3 || seeds.Length > ExperimentalGroupCapacity)
                throw new ArgumentException("Configure one experimental group of three to six units per World.");

            var members = new GroupMember[seeds.Length];
            for (int i = 0; i < seeds.Length; i++)
            {
                Entity entity = seeds[i].Entity;
                if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<UnitTag>(entity) ||
                    EntityManager.HasComponent<Prefab>(entity) || !EntityManager.HasComponent<UnitId>(entity))
                    throw new ArgumentException("Each group member must be a live unit.");
                members[i] = new GroupMember { Seed = seeds[i], Id = EntityManager.GetComponentData<UnitId>(entity).Value };
            }
            Array.Sort(members, (a, b) => a.Id.CompareTo(b.Id));
            for (int i = 1; i < members.Length; i++)
                if (members[i - 1].Id == members[i].Id)
                    throw new ArgumentException("Experimental units must have unique stable IDs.");

            _groupOccupants = GetEntityQuery(ComponentType.ReadOnly<UnitTag>());
            _groupAllowReentry = allowReentry;
            _groupSpawnGeneration = World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0;
            _groupMembers = new NativeArray<GroupMember>(members, Allocator.Persistent);
            _groupNeighbors = new NativeArray<OrcaAgentInput>(ExperimentalGroupCapacity - 1, Allocator.Persistent);
            _groupScratch = new NativeArray<OrcaConstraint>(ExperimentalGroupCapacity - 1, Allocator.Persistent);
            _groupFrame = new NativeReference<GroupFrame>(Allocator.Persistent);
        }

        internal GroupFrame ExperimentalGroupFrame => _groupFrame.IsCreated ? _groupFrame.Value : default;
        internal GroupMemberFrame ExperimentalGroupMemberFrame(int index) => _groupMembers[index].Frame;
        internal bool ExperimentalGroupAllocated => _groupMembers.IsCreated;
        internal static int ExperimentalGroupMemberBytes => Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<GroupMember>();
        internal static int ExperimentalGroupScratchBytes => (ExperimentalGroupCapacity - 1) *
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<OrcaConstraint>();
        internal static int ExperimentalGroupNeighborBytes => (ExperimentalGroupCapacity - 1) *
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<OrcaAgentInput>();
        internal static int ExperimentalGroupPayloadBytes(int count) =>
            count * ExperimentalGroupMemberBytes + ExperimentalGroupScratchBytes + ExperimentalGroupNeighborBytes +
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<GroupFrame>();

        private void DisposeExperimentalGroup()
        {
            if (!_groupMembers.IsCreated) return;
            _groupObserverFence.Complete(); // ON-only teardown fence.
            _groupMembers.Dispose();
            _groupNeighbors.Dispose();
            _groupScratch.Dispose();
            _groupFrame.Dispose();
        }

        private JobHandle ScheduleExperimentalGroup(MoveUnitsJob legacy,
            bool hasGrid, JobHandle input)
        {
            var job = new SolveAndApplyGroup
            {
                Epoch = ++_groupEpoch, Occupants = _groupOccupants.CalculateEntityCount(),
                SpawnGeneration = World.GetExistingSystemManaged<UnitSpawnSystem>()?.Generation ?? 0,
                ExpectedSpawnGeneration = _groupSpawnGeneration,
                GridGeneration = World.GetExistingSystemManaged<UnitNavigationSystem>()?.Generation ?? 0,
                Grid = legacy.Grid, HasGrid = hasGrid, NavigationEnabled = legacy.NavigationEnabled,
                DeltaTime = legacy.DeltaTime, Diameter = legacy.Diameter, HistoryGap = _groupHistoryGap,
                AllowReentry = _groupAllowReentry,
                Tags = GetComponentLookup<UnitTag>(true), Ids = GetComponentLookup<UnitId>(true),
                Stats = GetComponentLookup<UnitStats>(true), Targets = GetComponentLookup<UnitMoveTarget>(true),
                Navigation = GetComponentLookup<UnitNavigationState>(true), Progress = GetComponentLookup<UnitMovementProgress>(true),
                Arrival = GetComponentLookup<UnitArrivalState>(true), Transforms = GetComponentLookup<LocalTransform>(),
                Members = _groupMembers, Neighbors = _groupNeighbors, Scratch = _groupScratch, Result = _groupFrame
            };
            _groupHistoryGap = false;
            return job.Schedule(JobHandle.CombineDependencies(input, _groupObserverFence));
        }

        internal JobHandle ScheduleExperimentalGroupObservation(ComponentLookup<LocalTransform> transforms, JobHandle input)
        {
            if (!_groupMembers.IsCreated || _groupHistoryGap) return input;
            _groupObserverFence = new ObserveGroupOverlap
            {
                Epoch = _groupEpoch, Transforms = transforms, Members = _groupMembers, Result = _groupFrame
            }.Schedule(JobHandle.CombineDependencies(input, Dependency));
            return _groupObserverFence;
        }

        [BurstCompile]
        private struct ObserveGroupOverlap : IJob
        {
            internal ulong Epoch;
            [ReadOnly] internal ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] internal NativeReference<GroupFrame> Result;
            internal NativeArray<GroupMember> Members;

            public void Execute()
            {
                var batch = Result.Value;
                if (batch.Epoch != Epoch) return;
                for (int i = 0; i < Members.Length; i++)
                {
                    var member = Members[i];
                    ref var frame = ref member.Frame;
                    if (!frame.HasPosition || frame.Input.Epoch != Epoch || frame.ObservedEpoch == Epoch ||
                        !Transforms.TryGetComponent(frame.Entity, out var transform))
                        continue;
                    frame.ObservedEpoch = Epoch;
                    frame.PostOverlap = transform.Position.xz;
                    frame.Correction = frame.PostOverlap - frame.PostApply;
                    frame.NetVelocity = (frame.PostOverlap - frame.Input.Position) / batch.DeltaTime;
                    Members[i] = member;
                }
            }
        }

        [BurstCompile]
        private struct SolveAndApplyGroup : IJob
        {
            internal ulong Epoch;
            internal int Occupants;
            internal uint SpawnGeneration, ExpectedSpawnGeneration;
            internal long GridGeneration;
            internal float DeltaTime, Diameter;
            internal bool HasGrid, NavigationEnabled, HistoryGap, AllowReentry;
            [ReadOnly] internal SpatialGrid Grid;
            [ReadOnly] internal ComponentLookup<UnitTag> Tags;
            [ReadOnly] internal ComponentLookup<UnitId> Ids;
            [ReadOnly] internal ComponentLookup<UnitStats> Stats;
            [ReadOnly] internal ComponentLookup<UnitMoveTarget> Targets;
            [ReadOnly] internal ComponentLookup<UnitNavigationState> Navigation;
            [ReadOnly] internal ComponentLookup<UnitMovementProgress> Progress;
            [ReadOnly] internal ComponentLookup<UnitArrivalState> Arrival;
            internal ComponentLookup<LocalTransform> Transforms;
            internal NativeArray<GroupMember> Members;
            internal NativeArray<OrcaAgentInput> Neighbors;
            internal NativeArray<OrcaConstraint> Scratch;
            internal NativeReference<GroupFrame> Result;

            public void Execute()
            {
                var result = new GroupFrame { Epoch = Epoch, Occupants = Occupants, Minimum = double.NaN, DeltaTime = DeltaTime };
                var previousBatch = Result.Value;
                bool recovering = AllowReentry && previousBatch.Recovery is
                    (GroupRecovery.Quarantined or GroupRecovery.AwaitingObservation);
                bool observedRest = recovering && HasObservedRest(previousBatch);
                var failure = GroupOutcome.Off;
                var provenanceFailure = GroupOutcome.Off;
                ulong provenanceUnit = 0;
                for (int i = 0; i < Members.Length; i++)
                {
                    var member = Members[i];
                    var previous = member.Frame;
                    member.Frame = default;
                    var status = BuildSnapshot(ref member, previous, observedRest);
                    if (provenanceFailure == GroupOutcome.Off &&
                        status is (GroupOutcome.StaleIdentity or GroupOutcome.StaleEpoch or GroupOutcome.ExternalDiscontinuity))
                    {
                        provenanceFailure = status;
                        provenanceUnit = member.Id;
                    }
                    Members[i] = member;
                    if (status != GroupOutcome.Off && failure == GroupOutcome.Off)
                    {
                        failure = status;
                        result.FailureA = member.Id;
                    }
                }
                if (Occupants > ExperimentalGroupCapacity) failure = GroupOutcome.CapacityExceeded;
                else if (Occupants != Members.Length) failure = GroupOutcome.IncompleteNeighborhood;
                else if (AllowReentry && provenanceFailure != GroupOutcome.Off)
                {
                    failure = provenanceFailure;
                    result.FailureA = provenanceUnit;
                }
                if (AllowReentry && (provenanceFailure != GroupOutcome.Off ||
                    failure is GroupOutcome.IncompleteNeighborhood or GroupOutcome.CapacityExceeded ||
                    previousBatch.Recovery is GroupRecovery.Blocked or GroupRecovery.Rejected))
                {
                    result.Recovery = GroupRecovery.Blocked;
                    if (failure == GroupOutcome.Off) failure = GroupOutcome.MissingHistory;
                }
                else if (AllowReentry && failure is (GroupOutcome.KnownCorrectedHistory or GroupOutcome.UnsupportedOwner))
                    result.Recovery = GroupRecovery.Quarantined;
                else if (recovering && !observedRest && failure == GroupOutcome.MissingHistory)
                {
                    result.Recovery = GroupRecovery.AwaitingObservation;
                    failure = GroupOutcome.AwaitingFreshObservation;
                }
                result.Outcome = failure == GroupOutcome.Off ? ResolveAndValidate(ref result) : failure;
                if (result.Outcome is GroupOutcome.Applied or GroupOutcome.SafeClipped)
                {
                    ApplyAll(ref result);
                    if (observedRest) result.Recovery = GroupRecovery.Accepted;
                }
                else if (observedRest && failure == GroupOutcome.Off) result.Recovery = GroupRecovery.Rejected;
                Result.Value = result;
            }

            private bool HasObservedRest(GroupFrame previous)
            {
                // The only other position writer in the controlled interval is observed Overlap.
                // Rest is established by actual samples, not by choosing a fallback velocity.
                if (previous.Epoch + 1 != Epoch || previous.Writes != 0 || previous.Occupants != Members.Length ||
                    !(previous.DeltaTime > 0) || !math.isfinite(previous.DeltaTime)) return false;
                for (int i = 0; i < Members.Length; i++)
                {
                    var frame = Members[i].Frame;
                    if (!frame.HasPosition || frame.Input.Epoch != previous.Epoch || frame.ObservedEpoch != previous.Epoch ||
                        !frame.Input.Position.Equals(frame.PostApply) || !frame.PostApply.Equals(frame.PostOverlap)) return false;
                    for (int j = 0; j < i; j++)
                    {
                        float2 other = Members[j].Frame.Input.Position;
                        if (!ValidateExperimentalPairSeparation(frame.Input.Position, other, frame.PostOverlap, other,
                            Diameter, out _)) return false;
                    }
                }
                return true;
            }

            private GroupOutcome BuildSnapshot(ref GroupMember member, GroupMemberFrame previous, bool observedRest)
            {
                Entity entity = member.Seed.Entity;
                if (SpawnGeneration != ExpectedSpawnGeneration || !Tags.HasComponent(entity) ||
                    !Ids.TryGetComponent(entity, out var id) || id.Value != member.Id ||
                    !Transforms.TryGetComponent(entity, out var transform))
                    return GroupOutcome.StaleIdentity;

                ref var frame = ref member.Frame;
                frame.Entity = entity;
                frame.SpawnGeneration = SpawnGeneration;
                frame.GridGeneration = GridGeneration;
                frame.HasPosition = true;
                frame.PostApply = transform.Position.xz;
                frame.Input = new OrcaAgentInput
                {
                    Id = member.Id, Epoch = Epoch, Position = frame.PostApply, Radius = Diameter * .5f,
                    Movement = member.Seed.Locked ? OrcaMovement.Locked : OrcaMovement.Cooperative
                };
                if (!Targets.TryGetComponent(entity, out var target) || !math.all(math.isfinite(frame.Input.Position)))
                    return GroupOutcome.UnsupportedOwner;

                // Even when an owner is temporarily unavailable, establish observer continuity
                // before considering it eligible for a later recovery.
                if (AllowReentry && Epoch > 1)
                {
                    if (HistoryGap || previous.ObservedEpoch == 0 || previous.ObservedEpoch + 1 != Epoch)
                        return GroupOutcome.StaleEpoch;
                    if (!previous.PostOverlap.Equals(frame.Input.Position))
                        return GroupOutcome.ExternalDiscontinuity;
                }

                bool hasTarget = Targets.IsComponentEnabled(entity);
                if (member.Seed.Locked)
                {
                    if (hasTarget || (Epoch == 1 && (!member.Seed.HasVelocity || !member.Seed.Velocity.Equals(float2.zero))))
                        return GroupOutcome.UnsupportedOwner;
                    // No enabled target means neither legacy nor experimental Movement can move this unit.
                    frame.Owner = GroupOwner.Locked;
                }
                else
                {
                    if (!hasTarget || !TryBuildIntent(entity, target, ref frame))
                        return GroupOutcome.UnsupportedOwner;
                }

                if (HistoryGap) return GroupOutcome.StaleEpoch;
                if (Epoch == 1)
                {
                    if (!member.Seed.HasVelocity) return GroupOutcome.MissingHistory;
                    frame.Input.Velocity = member.Seed.Velocity;
                    frame.VelocitySource = PairVelocitySource.Seed;
                    return GroupOutcome.Off;
                }
                if (previous.ObservedEpoch + 1 != Epoch || previous.ObservedEpoch == 0)
                    return GroupOutcome.StaleEpoch;
                if (!previous.PostOverlap.Equals(frame.Input.Position))
                    return GroupOutcome.ExternalDiscontinuity;
                if (!previous.Correction.Equals(float2.zero))
                    return GroupOutcome.KnownCorrectedHistory;
                if (observedRest)
                {
                    frame.ObservedRestVelocity = true;
                    frame.Input.Velocity = float2.zero;
                    frame.ObservedVelocity = float2.zero;
                    frame.VelocitySource = PairVelocitySource.Observed;
                    return GroupOutcome.Off;
                }
                if (member.ExecutionEpoch + 1 != Epoch || member.ExecutionEpoch == 0)
                    return GroupOutcome.MissingHistory;
                if (!TryExperimentalPredictionVelocity(member.ExecutionStart, member.ExecutionEnd, frame.Input.Position,
                    member.ExecutionStep, member.ExecutionDelta, frame.Input.MaxSpeed, out frame.ObservedVelocity,
                    out frame.Input.Velocity, out frame.VelocitySource))
                    return GroupOutcome.MissingHistory;
                return GroupOutcome.Off;
            }

            private bool TryBuildIntent(Entity entity, UnitMoveTarget target, ref GroupMemberFrame frame)
            {
                if (!Stats.TryGetComponent(entity, out var stats) || !(stats.MovementSpeed > 0) ||
                    !Arrival.TryGetComponent(entity, out var arrival) || !arrival.HasCommand ||
                    arrival.Status != ArrivalStatus.Approaching ||
                    Progress.TryGetComponent(entity, out var progress) && progress.State != UnitMovementState.Moving)
                    return false;
                frame.CommandVersion = arrival.CommandVersion;
                float2 destination = target.DestinationXZ;
                frame.Owner = GroupOwner.Direct;
                if (NavigationEnabled)
                {
                    if (!HasGrid || !Navigation.TryGetComponent(entity, out var nav) || !nav.Active ||
                        nav.Command == 0 || nav.TargetVersion == 0 || nav.Generation != GridGeneration ||
                        nav.Owner != entity || nav.Status != NavigationMoveStatus.Following ||
                        !UnitNavigationState.TrySteer(Navigation, true, entity, destination, out destination, out _) ||
                        nav.Recovery.OwnsSteering || nav.Flow.HasSegment)
                        return false;
                    frame.Owner = GroupOwner.Following;
                    frame.TargetVersion = nav.TargetVersion;
                    frame.NavigationCommand = nav.Command;
                    frame.RouteVersion = nav.SlotVersion;
                    frame.RouteSlot = nav.Slot;
                    frame.Request = nav.RequestId;
                }
                float2 offset = destination - frame.Input.Position;
                if (!math.all(math.isfinite(offset)) || math.lengthsq(offset) <= math.square(stats.MovementSpeed * DeltaTime))
                    return false;
                frame.Input.MaxSpeed = stats.MovementSpeed;
                frame.Input.PreferredVelocity = LocalAvoidance.DesiredVelocity(offset, stats.MovementSpeed, DeltaTime);
                return true;
            }

            private GroupOutcome ResolveAndValidate(ref GroupFrame result)
            {
                int neighborCount = Members.Length - 1;
                var settings = new OrcaSolveSettings
                {
                    Epoch = Epoch, DeltaTime = DeltaTime, TimeHorizon = ExperimentalGroupHorizon,
                    CompleteNeighborhood = true, ConstraintBudget = neighborCount
                };
                for (int i = 0; i < Members.Length; i++)
                {
                    var member = Members[i];
                    ref var frame = ref member.Frame;
                    frame.NeighborCount = neighborCount;
                    if (!member.Seed.Locked)
                    {
                        int n = 0;
                        for (int j = 0; j < Members.Length; j++)
                            if (i != j) Neighbors[n++] = Members[j].Frame.Input;
                        var solved = OrcaSolver.Solve(frame.Input, Neighbors.GetSubArray(0, neighborCount).AsReadOnly(),
                            settings, Scratch);
                        frame.AttemptedSolve = true;
                        frame.SolverStatus = solved.Status;
                        frame.ConstraintCount = solved.ConstraintCount;
                        frame.Resolved = solved.Velocity;
                    }
                    else frame.SolverStatus = OrcaSolveStatus.Locked;
                    Members[i] = member;
                }

                bool clipped = false;
                for (int i = 0; i < Members.Length; i++)
                {
                    var member = Members[i];
                    ref var frame = ref member.Frame;
                    result.FailureA = member.Id;
                    if (member.Seed.Locked) continue;
                    switch (frame.SolverStatus)
                    {
                        case OrcaSolveStatus.Solved: break;
                        case OrcaSolveStatus.InitialOverlap: return GroupOutcome.InitialOverlap;
                        case OrcaSolveStatus.Infeasible: return GroupOutcome.Infeasible;
                        case OrcaSolveStatus.ScratchCapacityExceeded: return GroupOutcome.CapacityExceeded;
                        case OrcaSolveStatus.IncompleteNeighborhood: return GroupOutcome.IncompleteNeighborhood;
                        default: return GroupOutcome.SolverRejected;
                    }
                    float2 step = frame.Resolved * DeltaTime;
                    float2 start = frame.Input.Position;
                    if (NavigationEnabled)
                    {
                        // The same read-only ECS lookup is protected throughout this serial job.
                        var constraint = Navigation[frame.Entity].Constraint;
                        frame.Candidate = constraint.LimitStep(Grid, frame.Entity, start, step, Diameter);
                        if (!constraint.Allows(start, start + frame.Candidate))
                        {
                            Members[i] = member;
                            return GroupOutcome.UnsafeBatch;
                        }
                    }
                    else frame.Candidate = step;
                    clipped |= !(start + step).Equals(start + frame.Candidate);
                    Members[i] = member;
                }

                bool safe = true;
                result.Minimum = double.PositiveInfinity;
                for (int i = 0; i < Members.Length - 1; i++)
                {
                    var a = Members[i].Frame;
                    for (int j = i + 1; j < Members.Length; j++)
                    {
                        var b = Members[j].Frame;
                        bool pairSafe = ValidateExperimentalPairSeparation(a.Input.Position, b.Input.Position,
                            a.Input.Position + a.Candidate, b.Input.Position + b.Candidate, Diameter, out double minimum);
                        if (safe && !pairSafe)
                        {
                            result.FailureA = a.Input.Id;
                            result.FailureB = b.Input.Id;
                        }
                        safe &= pairSafe;
                        result.PairChecks++;
                        result.Minimum = math.min(result.Minimum, minimum);
                    }
                }
                if (!safe) return GroupOutcome.UnsafeBatch;
                result.FailureA = result.FailureB = 0;
                return clipped ? GroupOutcome.SafeClipped : GroupOutcome.Applied;
            }

            private void ApplyAll(ref GroupFrame result)
            {
                var turn = new MoveUnitsJob { DeltaTime = DeltaTime };
                for (int i = 0; i < Members.Length; i++)
                {
                    var member = Members[i];
                    ref var frame = ref member.Frame;
                    float2 start = frame.Input.Position;
                    if (!member.Seed.Locked)
                    {
                        var transform = Transforms[frame.Entity];
                        if (!frame.Candidate.Equals(float2.zero)) turn.Turn(ref transform, frame.Candidate);
                        transform.Position.xz = start + frame.Candidate;
                        Transforms[frame.Entity] = transform;
                        frame.PostApply = transform.Position.xz;
                        frame.Applied = frame.PostApply - start;
                        result.Writes++;
                    }
                    member.ExecutionEpoch = Epoch;
                    member.ExecutionStart = start;
                    member.ExecutionEnd = frame.PostApply;
                    member.ExecutionDelta = DeltaTime;
                    float2 plan = frame.Resolved * DeltaTime;
                    member.ExecutionStep = (start + plan).Equals(frame.PostApply) ? plan : frame.Candidate;
                    Members[i] = member;
                }
            }
        }
    }
}
