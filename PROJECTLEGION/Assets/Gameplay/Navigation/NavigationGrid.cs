using System;
using System.Threading;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    internal readonly struct NavigationNode
    {
        internal readonly float Height;
        internal readonly float TraversalCost;
        internal readonly bool HasSurface;
        internal readonly bool Walkable;

        internal NavigationNode(float height, float cost, byte flags)
        {
            Height = height;
            TraversalCost = cost;
            HasSurface = (flags & 1) != 0;
            Walkable = (flags & 2) != 0;
        }
    }

    /// <summary>Owns a static, single-surface navigation graph. Dispose once after all queries.</summary>
    internal sealed class NavigationGrid : IDisposable
    {
        internal const float DefaultTraversalCost = 1f;
        internal const float MaxTraversalCost = 64f;
        internal static float ValidateCost(float cost) => math.isfinite(cost)
            ? math.clamp(cost, DefaultTraversalCost, MaxTraversalCost) : DefaultTraversalCost;

        private NativeArray<float> _heights, _costs;
        private NativeArray<byte> _flags, _connections;
        private JobHandle _readers;
        private bool _hasReaders;
        private static long _nextGeneration;
        internal bool IsCreated => _heights.IsCreated;
        internal bool AcceptsQueries => IsCreated && !_gated;
        private bool _gated;
        internal void GateQueries() => _gated = true;
        internal long Generation { get; } = Interlocked.Increment(ref _nextGeneration);
        internal int2 Size { get; }
        internal float2 Origin { get; }
        internal float CellSize { get; }
        internal long PayloadBytes => _heights.IsCreated ? (long)_heights.Length * 10 : 0;
        internal NavigationGraphView AsReadOnly() =>
            new NavigationGraphView(Size, CellSize, _heights.AsReadOnly(), _costs.AsReadOnly(),
                _flags.AsReadOnly(), _connections.AsReadOnly());

        internal NavigationGrid(int2 size, float2 origin, float cellSize)
        {
            Size = size;
            Origin = origin;
            CellSize = cellSize;
            int length = size.x * size.y;
            try
            {
                _heights = new NativeArray<float>(length, Allocator.Persistent);
                _costs = new NativeArray<float>(length, Allocator.Persistent);
                _flags = new NativeArray<byte>(length, Allocator.Persistent);
                _connections = new NativeArray<byte>(length, Allocator.Persistent);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool Contains(int2 cell) => math.all(cell >= 0 & cell < Size);
        private int Index(int2 cell) => cell.y * Size.x + cell.x;
        internal float2 Center(int2 cell) => Origin + ((float2)cell + 0.5f) * CellSize;

        internal bool TryWorldToCell(float2 position, out int2 cell)
        {
            cell = default;
            double2 fractional = ((double2)position - (double2)Origin) / CellSize;
            if (!math.all(fractional >= 0 & fractional < (double2)Size))
                return false;
            cell = (int2)fractional;
            return true;
        }

        internal bool TryGetNode(int2 cell, out NavigationNode node)
        {
            node = default;
            if (!Contains(cell))
                return false;
            int index = Index(cell);
            node = new NavigationNode(_heights[index], _costs[index], _flags[index]);
            return true;
        }

        internal void SetNode(int2 cell, float height, float cost, byte flags)
        {
            int index = Index(cell);
            _heights[index] = height;
            _costs[index] = cost;
            _flags[index] = flags;
        }

        // Cardinal directions are 0–3, diagonals 4–7. Opposite directions differ by 2.
        internal static int2 Offset(int direction)
        {
            switch (direction)
            {
                case 0: return new int2(1, 0);
                case 1: return new int2(0, 1);
                case 2: return new int2(-1, 0);
                case 3: return new int2(0, -1);
                case 4: return new int2(1, 1);
                case 5: return new int2(-1, 1);
                case 6: return new int2(-1, -1);
                default: return new int2(1, -1);
            }
        }

        internal bool IsConnected(int2 cell, int direction) =>
            _connections.IsCreated && (uint)direction < 8 && Contains(cell) &&
            (_connections[Index(cell)] & (1 << direction)) != 0;

        internal void Connect(int2 from, int2 to, int direction)
        {
            ConnectDirected(from, direction);
            ConnectDirected(to, direction ^ 2);
        }

        internal void ConnectDirected(int2 from, int direction)
        {
            int index = Index(from);
            _connections[index] |= (byte)(1 << direction);
        }

        internal bool TryGetNeighbor(int2 from, int direction, out int2 to, out double cost)
        {
            to = default;
            cost = 0;
            if (!_connections.IsCreated || !Contains(from) ||
                !AsReadOnly().TryGetNeighbor(Index(from), direction, out int index, out cost))
                return false;

            to = new int2(index % Size.x, index / Size.x);
            return true;
        }

        // Only used on an unpublished recovery scratch grid without scheduled readers.
        internal void CopyFrom(NavigationGrid source)
        {
            _heights.CopyFrom(source._heights);
            _costs.CopyFrom(source._costs);
            _flags.CopyFrom(source._flags);
            _connections.CopyFrom(source._connections);
        }

        internal void ExcludeOccupant(float2 center, float clearance, int2 start)
        {
            int2 min = math.max(0, (int2)math.floor((center - clearance - Origin) / CellSize));
            int2 max = math.min(Size - 1, (int2)math.floor((center + clearance - Origin) / CellSize));
            for (int y = min.y; y <= max.y; y++)
            for (int x = min.x; x <= max.x; x++)
            {
                var cell = new int2(x, y);
                if (cell.Equals(start) || math.distancesq(Center(cell), center) > clearance * clearance) continue;
                int index = Index(cell);
                for (int d = 0; d < 8; d++)
                {
                    int2 adjacent = cell + Offset(d);
                    if (Contains(adjacent))
                        _connections[Index(adjacent)] &= (byte)~(1 << (d ^ 2));
                }
                _flags[index] = 0;
                _connections[index] = 0;
            }
        }

        public void Dispose()
        {
            Retire().Complete();
        }

        internal void RegisterReader(JobHandle handle)
        {
            if (!_hasReaders)
            {
                _hasReaders = true;
                _readers = handle;
            }
            else if (_readers.IsCompleted)
            {
                _readers.Complete();
                _readers = handle;
            }
            else
                _readers = JobHandle.CombineDependencies(_readers, handle);
        }

        internal JobHandle Retire()
        {
            if (!IsCreated)
                return default;
            if (_hasReaders && !_readers.IsCompleted)
            {
                var a = _heights.Dispose(_readers);
                var b = _costs.Dispose(_readers);
                var c = _flags.Dispose(_readers);
                var d = _connections.Dispose(_readers);
                return JobHandle.CombineDependencies(JobHandle.CombineDependencies(a, b),
                    JobHandle.CombineDependencies(c, d));
            }
            if (_hasReaders)
                _readers.Complete();
            if (_heights.IsCreated) _heights.Dispose();
            if (_costs.IsCreated) _costs.Dispose();
            if (_flags.IsCreated) _flags.Dispose();
            if (_connections.IsCreated) _connections.Dispose();
            return default;
        }
    }

    internal readonly struct NavigationGraphView
    {
        internal readonly int2 Size;
        private readonly double _cellSize;
        private readonly NativeArray<float>.ReadOnly _heights, _costs;
        private readonly NativeArray<byte>.ReadOnly _flags, _connections;

        internal NavigationGraphView(int2 size, double cellSize, NativeArray<float>.ReadOnly heights,
            NativeArray<float>.ReadOnly costs, NativeArray<byte>.ReadOnly flags,
            NativeArray<byte>.ReadOnly connections)
        {
            Size = size;
            _cellSize = cellSize;
            _heights = heights;
            _costs = costs;
            _flags = flags;
            _connections = connections;
        }

        internal int Index(int2 cell) => cell.y * Size.x + cell.x;
        internal int2 Cell(int index) => new int2(index % Size.x, index / Size.x);
        internal bool IsWalkable(int2 cell) =>
            math.all(cell >= 0 & cell < Size) && (_flags[Index(cell)] & 2) != 0;

        internal bool TryGetNeighbor(int from, int direction, out int to, out double cost)
        {
            to = -1;
            cost = 0;
            if ((uint)direction >= 8 || (_connections[from] & (1 << direction)) == 0)
                return false;

            int2 offset = NavigationGrid.Offset(direction);
            to = from + offset.y * Size.x + offset.x;
            cost = Distance(from, to, direction < 4 ? 1 : 2) * (((double)_costs[from] + _costs[to]) * 0.5);
            return true;
        }

        internal double Distance(int from, int to)
        {
            double2 delta = (double2)Cell(to) - Cell(from);
            return Distance(from, to, math.dot(delta, delta));
        }

        private double Distance(int from, int to, double horizontalCellsSquared)
        {
            double rise = (double)_heights[to] - _heights[from];
            return math.sqrt(_cellSize * _cellSize * horizontalCellsSquared + rise * rise);
        }
    }
}
