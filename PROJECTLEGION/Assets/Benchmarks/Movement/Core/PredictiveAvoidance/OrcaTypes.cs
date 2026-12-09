using Unity.Mathematics;

namespace ProjectLegion.Benchmarks.Orca
{
    public enum OrcaMovement : byte { Cooperative, Locked }
    public enum OrcaSolveStatus : byte
    {
        Solved, Locked, InitialOverlap, Infeasible, IncompleteNeighborhood, InvalidInput, ScratchCapacityExceeded
    }

    public struct OrcaAgentInput
    {
        public ulong Id, Epoch;
        public float2 Position, Velocity, PreferredVelocity;
        public float Radius, MaxSpeed;
        public OrcaMovement Movement;
    }

    public struct OrcaSolveSettings
    {
        public ulong Epoch;
        // Use the same horizon for every cooperative pair in the snapshot.
        public float TimeHorizon, DeltaTime;
        public int ConstraintBudget;
        public bool CompleteNeighborhood;
    }

    public struct OrcaConstraint
    {
        // dot(Velocity - Point, Normal) >= 0.
        public ulong NeighborId;
        public double2 Point, Normal;
    }

    public struct OrcaSolveResult
    {
        public OrcaSolveStatus Status;
        // Valid as a feasible velocity only for Solved. Locked is a movement policy.
        public float2 Velocity;
        public int ConstraintCount;
        public double MaxResidual;
        public ulong BlockingNeighbor;
    }
}
