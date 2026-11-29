using Unity.Entities;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    internal enum NavigationRecoveryPhase : byte
    {
        Idle, Queued, Searching, Detour, Cooldown
    }

    internal struct UnitNavigationRecoveryState
    {
        internal double StartedAt, LastProgressAt, RetryAt;
        internal float BestDistance;
        internal float2 Pivot, Exit;
        internal Entity Blocker;
        internal float2 BlockerPosition;
        internal uint ProbeBaseline;
        internal byte Segment;
        internal NavigationRecoveryPhase Phase;
        internal LocalDetourOutcome Outcome;
        internal ulong Occupancy, Request;
        internal NavigationMovementConstraint LocalConstraint;

        internal bool OwnsSteering => Segment != 0 || Phase != NavigationRecoveryPhase.Idle;
        internal bool Holding => Phase is NavigationRecoveryPhase.Queued or NavigationRecoveryPhase.Searching
            or NavigationRecoveryPhase.Cooldown;
        internal bool HasLocalConstraint => Phase == NavigationRecoveryPhase.Detour ||
            Holding && UsesLocalConstraint;
        internal bool UsesLocalConstraint;
        internal bool WaitForDetourClearance;
        internal bool FinalHandoffReady;
        internal float2 Target => Phase == NavigationRecoveryPhase.Detour || Segment != 1 ? Exit : Pivot;
    }
}
