using Unity.Entities;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    internal partial class UnitNavigationSystem
    {
        private const int MaxFittedSquad = 32;
        private const int MaxShiftCells = 4;
        private const int MaxRecoveryCells = 16384;
        // Extra node clearance only. Movement still clips the continuous step at full diameter.
        private const float CellMargin = .15f;
        private const float BlockerRadius = 9f;
        private NavigationGrid _wallGrid;
        private NavigationPathfinder _wallSearch;
        internal int WallSearches { get; private set; }
        internal int WallRoutes { get; private set; }

        private float2 FitFormation(in UnitNavigationState nav)
        {
            var formation = new RectangularFormation(nav.FormationCount, nav.CommandClick.xz,
                nav.FormationForward, nav.FormationSpacing);
            if (Fits(formation, nav.FormationCount, default)) return default;

            // Preserve assignment and spacing. A* still decides connectivity per recipient.
            int best = MaxShiftCells * MaxShiftCells + 1;
            float2 shift = default;
            for (int y = -MaxShiftCells; y <= MaxShiftCells; y++)
            for (int x = -MaxShiftCells; x <= MaxShiftCells; x++)
            {
                int distance = x * x + y * y;
                if (distance >= best || distance == 0) continue;
                float2 candidate = new float2(x, y) * _grid.CellSize;
                if (!Fits(formation, nav.FormationCount, candidate)) continue;
                best = distance;
                shift = candidate;
            }
            if (best > MaxShiftCells * MaxShiftCells)
                UnityEngine.Debug.LogWarning($"Command {nav.Command}: no complete {nav.FormationCount}-unit layout within {MaxShiftCells} cells. Invalid slots will remain blocked.");
            return shift;
        }

        private bool Fits(RectangularFormation formation, int count, float2 shift)
        {
            for (int i = 0; i < count; i++)
                if (!_grid.TryWorldToCell(formation.GetSlot(i) + shift, out var cell) ||
                    !_grid.TryGetNode(cell, out var node) || !node.Walkable) return false;
            return true;
        }

        // One synchronous fallback per command recipient after local search failed.
        // Never mutate the grid shared with the scheduler or invalidate other routes.
        internal bool TryWallRoute(ref UnitNavigationState nav, SpatialGrid snapshot, float2 position, float diameter)
        {
            if (!OwnsRoute(nav) || nav.RequestId != 0 || nav.FormationCount is < 1 or > MaxFittedSquad ||
                _grid.Size.x * _grid.Size.y > MaxRecoveryCells ||
                !TryFormationCells(position, nav.Destination, out var start, out var goal) ||
                !snapshot.TryQuery(position, BlockerRadius, nav.Owner, out var neighbors)) return false;

            bool copied = false;
            while (neighbors.MoveNext(out var other))
            {
                if (!EntityManager.HasComponent<UnitMoveTarget>(other.Entity) ||
                    EntityManager.IsComponentEnabled<UnitMoveTarget>(other.Entity)) continue;
                if (!copied)
                {
                    if (_wallGrid == null || !_wallGrid.Size.Equals(_grid.Size) ||
                        !_wallGrid.Origin.Equals(_grid.Origin) || _wallGrid.CellSize != _grid.CellSize)
                    {
                        _wallGrid?.Dispose();
                        _wallSearch?.Dispose();
                        _wallGrid = new NavigationGrid(_grid.Size, _grid.Origin, _grid.CellSize);
                        _wallSearch = new NavigationPathfinder(_grid.Size.x * _grid.Size.y);
                    }
                    _wallGrid.CopyFrom(_grid);
                    copied = true;
                }
                _wallGrid.ExcludeOccupant(other.PositionXZ, diameter + _grid.CellSize * CellMargin, start);
            }
            if (!copied) return false;
            nav.WallSearchAttempted = true;
            WallSearches++;
            var result = _wallSearch.Search(_wallGrid, start, goal);
            if (result.Status != NavigationPathStatus.Success || result.PathCount > NodesPerRoute)
                return true; // Retain cooldown and original route so removal of blockers can release it.

            int offset = nav.Slot * NodesPerRoute;
            for (int i = 0; i < result.PathCount; i++) _nodes[offset + i] = _wallSearch.PathNode(i);
            nav.SlotVersion = checked(++_routes[nav.Slot].Version);
            nav.Cursor = 0;
            nav.Count = result.PathCount;
            nav.Recovery = default;
            nav.Constraint = default;
            nav.Status = NavigationMoveStatus.WaitingForPath;
            WallRoutes++;
            return true;
        }
    }
}