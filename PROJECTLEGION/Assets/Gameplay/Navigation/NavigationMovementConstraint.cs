using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    // A copy of the local directed graph, scoped to one unit's current route segment.
    // Jobs consume this value without borrowing the route pool or the navigation snapshot.
    internal struct NavigationMovementConstraint
    {
        private float2 _origin;
        private float _cellSize;
        private int2 _min, _max;
        private ulong _edgesLow, _edgesHigh;
        private ushort _walkable;
        internal int2 MinCell => _min;
        internal int2 MaxCell => _max;

        internal static NavigationMovementConstraint Create(NavigationGrid graph, int2 from, int2 to) =>
            Create(graph, from, to, 0);

        internal static NavigationMovementConstraint CreateLocal(NavigationGrid graph, int2 from, int2 to) =>
            Create(graph, from, to, 1);

        private static NavigationMovementConstraint Create(NavigationGrid graph, int2 from, int2 to, int padding) =>
            Create(graph.AsReadOnly(), graph.Origin, graph.CellSize, from, to, padding);

        internal static NavigationMovementConstraint Create(NavigationGraphView graph, float2 origin, float cellSize,
            int2 from, int2 to, int padding)
        {
            if (math.any(math.abs(from - to) > 1))
                return default;
            var corridor = new NavigationMovementConstraint
            {
                _origin = origin, _cellSize = cellSize,
                _min = math.max(int2.zero, math.min(from, to) - padding),
                _max = math.min(graph.Size - 1, math.max(from, to) + padding)
            };
            for (int z = corridor._min.y; z <= corridor._max.y; z++)
            for (int x = corridor._min.x; x <= corridor._max.x; x++)
            {
                var cell = new int2(x, z);
                if (!graph.IsWalkable(cell))
                    continue;
                int index = corridor.Index(cell);
                corridor._walkable |= (ushort)(1 << index);
                for (int d = 0; d < 8; d++)
                {
                    if (!graph.TryGetNeighbor(graph.Index(cell), d, out _, out _)) continue;
                    ulong bit = 1ul << ((index & 7) * 8 + d);
                    if (index < 8) corridor._edgesLow |= bit;
                    else corridor._edgesHigh |= bit;
                }
            }
            return corridor;
        }

        private int Index(int2 cell) => (cell.x - _min.x) + 4 * (cell.y - _min.y);

        private bool Contains(int2 cell) => math.all(cell >= _min & cell <= _max) &&
            (_walkable & (1 << Index(cell))) != 0;

        private bool Connected(int2 from, int2 to)
        {
            if (!Contains(to))
                return false;
            int index = Index(from);
            ulong edges = index < 8 ? _edgesLow : _edgesHigh;
            for (int d = 0; d < 8; d++)
                if (math.all(NavigationGrid.Offset(d) == to - from))
                    return (edges & (1ul << ((index & 7) * 8 + d))) != 0;
            return false;
        }

        internal bool Allows(float2 from, float2 to)
        {
            if (_cellSize <= 0 || !math.all(math.isfinite(from) & math.isfinite(to)))
                return false;
            double2 start = ((double2)from - _origin) / _cellSize;
            double2 end = ((double2)to - _origin) / _cellSize;
            if (!math.all(start >= _min & start < (double2)_max + 1 &
                          end >= _min & end < (double2)_max + 1))
                return false;
            int2 cell = (int2)math.floor(start);
            int2 goal = (int2)math.floor(end);
            if (!Contains(cell) || !Contains(goal))
                return false;
            double2 delta = end - start;
            int2 direction = (int2)math.sign(delta);
            while (math.any(cell != goal))
            {
                double x = cell.x == goal.x ? double.PositiveInfinity :
                    (cell.x + (direction.x > 0 ? 1 : 0) - start.x) / delta.x;
                double z = cell.y == goal.y ? double.PositiveInfinity :
                    (cell.y + (direction.y > 0 ? 1 : 0) - start.y) / delta.y;
                if (math.abs(x - z) <= 1e-9)
                {
                    int2 sideX = cell + new int2(direction.x, 0);
                    int2 sideZ = cell + new int2(0, direction.y);
                    int2 diagonal = cell + direction;
                    if (!Connected(cell, diagonal) || !Connected(cell, sideX) || !Connected(sideX, diagonal) ||
                        !Connected(cell, sideZ) || !Connected(sideZ, diagonal))
                        return false;
                    cell = diagonal;
                }
                else
                {
                    int2 next = cell + (x < z ? new int2(direction.x, 0) : new int2(0, direction.y));
                    if (!Connected(cell, next))
                        return false;
                    cell = next;
                }
            }
            return true;
        }

        internal float2 LimitStep(SpatialGrid grid, Unity.Entities.Entity entity, float2 from, float2 step, float diameter)
        {
            step = grid.LimitUnitDisplacement(entity, from, step, diameter);
            return Clip(from, from + step) - from;
        }

        internal float2 Clip(float2 from, float2 to)
        {
            if (Allows(from, to))
                return to;
            float lower = 0, upper = 1;
            for (int i = 0; i < 8; i++)
            {
                float mid = (lower + upper) * .5f;
                if (Allows(from, math.lerp(from, to, mid))) lower = mid;
                else upper = mid;
            }
            return lower > 0 ? math.lerp(from, to, lower) : from;
        }
    }
}
