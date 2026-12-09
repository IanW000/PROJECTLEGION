using System;
using Unity.Collections;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    internal static class GameplayBenchmarkInput
    {
        internal const int Count = 100;
        internal const int Side = 48;
        internal const float Spacing = .9f;
        internal const float Delta = 1f / 30;
        internal const int Warmup = 180;
        internal const int Measurement = 900;
        internal static readonly float2 Destination = new float2(20.55f, 33.55f);

        internal static float2 Start(int index) => new float2(16.5f + index % 10 * Spacing, 10.5f + index / 10 * Spacing);
        internal static bool Walkable(int2 cell, bool wall) => !wall || cell.y != 23 || cell.x < 12 || cell.x > 29;

        internal static NavigationGrid CreateGrid(bool wall)
        {
            var grid = new NavigationGrid(new int2(Side), float2.zero, 1);
            for (int y = 0; y < Side; y++)
            for (int x = 0; x < Side; x++)
            {
                var cell = new int2(x, y);
                bool walkable = Walkable(cell, wall);
                grid.SetNode(cell, 0, 1, walkable ? (byte)3 : (byte)1);
                if (!walkable) continue;
                for (int direction = 0; direction < 4; direction++)
                {
                    int2 next = cell + NavigationGrid.Offset(direction);
                    if (grid.Contains(next) && Walkable(next, wall)) grid.ConnectDirected(cell, direction);
                }
            }
            return grid;
        }

        internal static void Validate(NavigationGrid grid)
        {
            using var storage = new NativeArray<FormationSlotAssignment.Unit>(Count, Allocator.Temp);
            var units = storage;
            for (int i = 0; i < Count; i++)
                units[i] = new FormationSlotAssignment.Unit { Id = (ulong)i + 1, Position = Start(i) };
            var formation = FormationSlotAssignment.Sort(units, Destination, Spacing);
            float diameter = 2 * LocalAvoidanceSettings.Default.CollisionRadius;
            for (int i = 0; i < Count; i++)
            {
                float2 target = formation.GetSlot(i);
                for (int j = 0; j < i; j++)
                    if (math.distance(Start(i), Start(j)) < diameter ||
                        math.distance(target, formation.GetSlot(j)) < diameter)
                        throw new InvalidOperationException("Benchmark spawn or Formation spacing is unsafe.");
                if (!grid.TryWorldToCell(units[i].Position, out var from) ||
                    !grid.TryWorldToCell(target, out var to) || !HasConnection(grid, from, to))
                    throw new InvalidOperationException($"No static route for benchmark slot {i}.");
            }
        }

        private static bool HasConnection(NavigationGrid grid, int2 from, int2 to)
        {
            if (!grid.AsReadOnly().IsWalkable(from) || !grid.AsReadOnly().IsWalkable(to)) return false;
            var visited = new bool[Side * Side];
            var queue = new int2[Side * Side];
            int write = 1;
            queue[0] = from;
            visited[from.y * Side + from.x] = true;
            for (int read = 0; read < write; read++)
            {
                int2 cell = queue[read];
                if (cell.Equals(to)) return true;
                for (int direction = 0; direction < 4; direction++)
                {
                    if (!grid.IsConnected(cell, direction)) continue;
                    int2 next = cell + NavigationGrid.Offset(direction);
                    int index = next.y * Side + next.x;
                    if (visited[index]) continue;
                    visited[index] = true;
                    queue[write++] = next;
                }
            }
            return false;
        }
    }
}
