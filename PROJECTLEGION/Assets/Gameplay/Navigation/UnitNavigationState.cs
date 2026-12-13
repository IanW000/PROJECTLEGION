using Unity.Entities;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    internal enum NavigationMoveStatus : byte
    {
        Idle, WaitingForPath, Attaching, Following, FinalApproach, Arrived, Unreachable, InvalidEndpoint,
        Backpressure, Invalidated, CapacityExceeded, AttachmentFailed
    }

    internal struct UnitNavigationState : IComponentData
    {
        // Recipients share the ID and metadata of one player command.
        internal ulong Command;
        internal float3 CommandClick;
        internal float2 FormationForward;
        internal float FormationSpacing;
        internal int FormationCount;
        internal float2 PreferredSlot;
        internal float DepartureDelay;
        internal DestinationKind Assignment;
        internal bool WallSearchAttempted;
        internal bool HasHeightHint;
        internal uint TargetVersion, Reset, ModeVersion;
        internal long Generation, RequestId;
        internal long QueueOrder, RequestedAt;
        internal Entity Owner;
        internal double RetrySince;
        internal int Slot, Count, Cursor;
        internal ulong SlotVersion;
        internal float2 Destination, Steering;
        internal NavigationMovementConstraint Constraint;
        internal UnitNavigationRecoveryState Recovery;
        internal UnitFlowNavigationState Flow;
        internal NavigationMoveStatus Status;
        internal bool Active;
        internal bool Failed => Status == NavigationMoveStatus.Invalidated || Status == NavigationMoveStatus.InvalidEndpoint ||
            Status == NavigationMoveStatus.Unreachable || Status == NavigationMoveStatus.CapacityExceeded ||
            Status == NavigationMoveStatus.AttachmentFailed;
        internal bool CanMove => Status == NavigationMoveStatus.Attaching || Status == NavigationMoveStatus.Following || Status == NavigationMoveStatus.FinalApproach;
        internal bool Final => Status == NavigationMoveStatus.FinalApproach;
        internal NavigationMovementConstraint MovementConstraint =>
            Recovery.HasLocalConstraint ? Recovery.LocalConstraint : Constraint;

        internal static bool TrySteer(in ComponentLookup<UnitNavigationState> states, bool navigationEnabled, Entity unit, float2 final,
            out float2 steering, out bool finalStep)
        {
            steering = final;
            finalStep = true;
            if (!navigationEnabled)
                return true;
            if (!states.TryGetComponent(unit, out var nav) || !nav.Active)
                return false;
            steering = nav.Recovery.OwnsSteering ? nav.Recovery.Target : nav.Steering;
            finalStep = !nav.Recovery.OwnsSteering && nav.Final;
            return nav.CanMove && !nav.Recovery.Holding && !nav.Recovery.WaitForDetourClearance && !nav.Recovery.FinalHandoffReady &&
                math.all(nav.Destination == final);
        }
    }
}
