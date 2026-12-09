using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    public static class GameplayBenchmarkInput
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

        internal const int CapacityGroupCount = 10;
        internal const int CapacityGroupSize = 100;
        internal const int CapacityCommandInterval = 120;
        internal const float CapacitySpacing = 1.1f;
        internal static readonly float2 CapacityCommonDestination = new float2(70, 76);

        internal static float2 CapacityGroupCenter(int group) => new float2(30 + 20 * (group % 5), 20 + 16 * (group / 5));

        internal static float2 CapacityStart(int group, int index) =>
            CapacityGroupCenter(group) + new float2(index % 10 - 4.5f, index / 10 - 4.5f) * CapacitySpacing;

        internal static float2 CapacityGroupDestination(int group) => CapacityGroupCenter(group) + new float2(0, 48);

        // The leading row leaves first so the trailing row does not drive through an unissued group.
        internal static int CapacityGroupAtBatch(int batch) => (batch + 5) % CapacityGroupCount;

        public static int CapacitySpawnGroups(bool small) => small ? 3 : CapacityGroupCount;
        public static int CapacitySpawnSize(bool small) => small ? 9 : CapacityGroupSize;
        internal static float2 CapacitySpawnCenter(bool small, int group) =>
            CapacityGroupCenter(small ? CapacityGroupAtBatch(group) : group);
        public static float CapacitySpawnSpacing => CapacitySpacing;
        public static UnityEngine.Vector3 CapacitySpawnerOrigin(bool small, int group)
        {
            float2 center = CapacitySpawnCenter(small, group);
            return new UnityEngine.Vector3(center.x, 0, center.y);
        }

        internal static float2 CapacitySpawnPosition(bool small, int index)
        {
            int size = CapacitySpawnSize(small);
            int side = small ? 3 : 10;
            int member = index % size;
            return CapacitySpawnCenter(small, index / size) +
                new float2(member % side - (side - 1) * .5f, member / side - (side - 1) * .5f) * CapacitySpacing;
        }

        internal static bool TryScenario(string profile, string scenario, out int count)
        {
            count = profile switch
            {
                "Legacy" when scenario is "A" or "B" or "C" => Count,
                "Capacity" when scenario is "K1" or "K2" => CapacityGroupCount * CapacityGroupSize,
                "Small" when scenario == "Small" => CapacitySpawnGroups(true) * CapacitySpawnSize(true),
                _ => 0
            };
            return count != 0;
        }

        internal static int CapacitySpawnIndex(float2 position, bool small)
        {
            int size = CapacitySpawnSize(small);
            int side = small ? 3 : 10;
            for (int group = 0; group < CapacitySpawnGroups(small); group++)
            {
                var cell = (int2)math.round((position - CapacitySpawnCenter(small, group)) /
                    CapacitySpacing + (side - 1) * .5f);
                if (math.any(cell < 0) || math.any(cell >= side)) continue;
                int index = group * size + cell.y * side + cell.x;
                if (math.distancesq(position, CapacitySpawnPosition(small, index)) <= .000001f) return index;
            }
            return -1;
        }

        internal static NavigationGrid CreateCapacityGrid() => CreateGrid(new int2(160, 128), false);

        internal static readonly float2 RecaptureOrigin = new float2(16.5f);
        internal static readonly float2 RecaptureClick = new float2(23.5f, 16.5f);
        internal static NavigationGrid CreateRecaptureGrid() => CreateGrid(new int2(36), false);

        public static string RecaptureProfile(string scenario) => scenario switch
        {
            "R1" or "R2" => "RecaptureRecoverable",
            "R3" => "RecaptureAllRelevant",
            "R4OFF" or "R4ON" => "RecaptureControl",
            _ => null
        };

        public static UnityEngine.Vector3[] RecaptureSpawns(string profile)
        {
            bool allRelevant = profile == "RecaptureAllRelevant";
            int count = profile == "RecaptureControl" ? 64 : 65;
            var offsets = new List<float2>();
            if (!NavigationLocalDetourSearch.RecaptureRegion.TryCreate(RecaptureOrigin, .7f, out var region))
                throw new InvalidOperationException("Recapture fixture is outside the proof domain.");
            var blocker = new float2(.8f, 0);
            for (int z = -5; z <= 5; z++)
            for (int x = -5; x <= 5; x++)
            {
                var offset = new float2(x, z) * .8f;
                if (math.all(offset == 0) || offset.Equals(blocker) ||
                    math.length(offset) >= NavigationLocalDetourSearch.OccupancyRadius + .69f)
                    continue;
                if (!allRelevant || !region.CanExclude(RecaptureOrigin + offset)) offsets.Add(offset);
            }
            offsets.Sort((left, right) =>
            {
                int byDistance = math.lengthsq(right).CompareTo(math.lengthsq(left));
                if (byDistance != 0) return byDistance;
                int byX = left.x.CompareTo(right.x);
                return byX != 0 ? byX : left.y.CompareTo(right.y);
            });
            var spawns = new UnityEngine.Vector3[count + 1];
            for (int i = 0; i < spawns.Length; i++)
            {
                float2 position = RecaptureOrigin + (i == 0 ? float2.zero : i == count ? blocker : offsets[i - 1]);
                spawns[i] = new UnityEngine.Vector3(position.x, 0, position.y);
            }
            return spawns;
        }

        internal static NavigationGrid CreateGrid(bool wall) => CreateGrid(new int2(Side), wall);

        private static NavigationGrid CreateGrid(int2 size, bool wall)
        {
            var grid = new NavigationGrid(size, float2.zero, 1);
            for (int y = 0; y < size.y; y++)
            for (int x = 0; x < size.x; x++)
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
