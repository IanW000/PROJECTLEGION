using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    // Command, target, grid, mode, reset and exact destination live in the enclosing navigation state.
    internal struct UnitFlowNavigationState
    {
        internal FlowFieldHandle Field;
        internal int2 From, To;
        internal bool HasSegment;
    }
}
