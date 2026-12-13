using Unity.Collections;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    internal enum DestinationKind : byte { Preferred, Shifted, Loose, NoSpace, InvalidStart }

    // The single-layer builder connects both directions. Label those components once
    // per immutable grid generation, so candidate checks never issue speculative paths.
    internal struct SquadDestinations
    {
        internal const int MaxUnits = 32;
        internal const int MaxCells = 16384;
        private const int ShiftRadius = 4;
        private const int LooseRadius = 8;
        private const float DepartureInterval = .36f;
        private const int MaxEntrySamples = 64;
        private const byte Crowded = 1;
        private const byte Taken = 2;

        [ReadOnly] internal NativeArray<int> Regions;
        internal int2 Size;
        internal float2 Origin;
        internal float CellSize, Diameter;

        internal static void Label(NavigationGrid grid, NativeArray<int> regions)
        {
            using var buffer = new NativeArray<int>(regions.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var queue = buffer;
            int label = 0;
            for (int seed = 0; seed < regions.Length; seed++)
            {
                if (regions[seed] != 0 || !grid.TryGetNode(new int2(seed % grid.Size.x, seed / grid.Size.x), out var node)
                    || !node.Walkable) continue;
                regions[seed] = ++label;
                queue[0] = seed;
                int tail = 1;
                for (int head = 0; head < tail; head++)
                {
                    int index = queue[head];
                    var cell = new int2(index % grid.Size.x, index / grid.Size.x);
                    for (int d = 0; d < 8; d++)
                    {
                        if (!grid.IsConnected(cell, d)) continue;
                        int2 neighbor = cell + NavigationGrid.Offset(d);
                        int next = neighbor.y * grid.Size.x + neighbor.x;
                        if (regions[next] != 0 || !grid.IsConnected(neighbor, d ^ 2)) continue;
                        regions[next] = label;
                        queue[tail++] = next;
                    }
                }
            }
        }

        private int Region(float2 point)
        {
            double2 local = ((double2)point - (double2)Origin) / CellSize;
            if (!math.all(local >= 0 & local < (double2)Size)) return 0;
            int2 cell = (int2)local;
            return Regions[cell.y * Size.x + cell.x];
        }

        private bool Fits(in FixedList512Bytes<float2> slots, in FixedList512Bytes<int> starts, float2 shift)
        {
            for (int i = 0; i < slots.Length; i++)
                if (starts[i] == 0 || Region(slots[i] + shift) != starts[i]) return false;
            return true;
        }

        internal void Resolve(NativeArray<FormationSlotAssignment.Unit> units, float2 click,
            float spacing, ref FixedList512Bytes<float2> slots,
            ref FixedList128Bytes<DestinationKind> kinds)
        {
            var starts = new FixedList512Bytes<int>();
            for (int i = 0; i < slots.Length; i++) starts.Add(Region(units[i].Position));
            if (spacing >= Diameter && Fits(slots, starts, default)) return;

            int best = ShiftRadius * ShiftRadius + 1;
            float2 shift = default;
            if (spacing >= Diameter)
            {
                for (int y = -ShiftRadius; y <= ShiftRadius; y++)
                for (int x = -ShiftRadius; x <= ShiftRadius; x++)
                {
                    int distance = x * x + y * y;
                    if (distance >= best || distance == 0) continue;
                    float2 offset = new float2(x, y) * CellSize;
                    if (!Fits(slots, starts, offset)) continue;
                    best = distance;
                    shift = offset;
                }
            }
            if (best <= ShiftRadius * ShiftRadius)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    slots[i] += shift;
                    kinds[i] = DestinationKind.Shifted;
                }
                return;
            }

            // Scan the same bounded disk in row-major order. Ties keep the first
            // cell. Units are already in FormationSlotAssignment's stable order.
            const int width = 2 * LooseRadius + 1;
            var reserved = new FixedList512Bytes<byte>();
            for (int cell = 0; cell < width * width; cell++) reserved.Add(0);
            int2 center = (int2)math.floor((click - Origin) / CellSize);
            float limit = math.square((Region(click) == 0 ? ShiftRadius : LooseRadius) * CellSize);
            for (int i = 0; i < slots.Length; i++)
            {
                kinds[i] = starts[i] == 0 ? DestinationKind.InvalidStart : DestinationKind.NoSpace;
                if (starts[i] == 0) continue;
                int nearest = -1;
                float closest = float.PositiveInfinity;
                for (int y = -LooseRadius; y <= LooseRadius; y++)
                for (int x = -LooseRadius; x <= LooseRadius; x++)
                {
                    int2 cell = center + new int2(x, y);
                    if (math.any(cell < 0 | cell >= Size) || Regions[cell.y * Size.x + cell.x] != starts[i]) continue;
                    float2 point = Origin + ((float2)cell + .5f) * CellSize;
                    float distance = math.distancesq(point, click);
                    if (distance > limit || distance >= closest) continue;
                    int index = (y + LooseRadius) * width + x + LooseRadius;
                    if (reserved[index] == Taken) continue;
                    // Trading nominal spacing for proximity is fine; physical separation is mandatory.
                    if (reserved[index] == Crowded) distance += spacing * spacing;
                    if (distance >= closest) continue;
                    nearest = index;
                    closest = distance;
                    slots[i] = point;
                    kinds[i] = DestinationKind.Loose;
                }
                if (nearest < 0) continue;
                reserved[nearest] = Taken;
                float clearance = math.max(spacing, Diameter);
                if (clearance <= CellSize) continue;
                for (int j = 0; j < width * width; j++)
                {
                    float2 delta = new float2(j % width - nearest % width, j / width - nearest / width);
                    float d = math.lengthsq(delta * CellSize);
                    if (d < Diameter * Diameter) reserved[j] = Taken;
                    else if (d < clearance * clearance && reserved[j] == 0) reserved[j] = Crowded;
                }
            }

        }

        private struct Rank : System.IComparable<Rank>
        {
            internal float Value;
            internal int Index;
            internal float2 Point;
            public int CompareTo(Rank other)
            {
                int order = Value.CompareTo(other.Value);
                return order != 0 ? order : Index.CompareTo(other.Index);
            }
        }

        // A short ray through the grid is only a departure hint. A* still chooses
        // each path. Require two consecutive one-cell cross sections.
        private bool NarrowEntry(float2 origin, float2 click, out float2 entry)
        {
            entry = default;
            float2 direction = math.normalizesafe(click - origin);
            bool vertical = math.abs(direction.y) > math.abs(direction.x);
            float2 side = vertical ? new float2(CellSize, 0) : new float2(0, CellSize);
            float2 step = vertical ? new float2(0, math.sign(direction.y) * CellSize)
                                   : new float2(math.sign(direction.x) * CellSize, 0);
            int samples = math.min(MaxEntrySamples, (int)math.floor(math.distance(origin, click) / CellSize));
            for (int s = 1; s <= samples; s++)
            {
                float2 probe = origin + direction * (s * CellSize);
                float2 center = Origin + (math.floor((probe - Origin) / CellSize) + .5f) * CellSize;
                for (int k = -1; k <= 1; k++)
                {
                    float2 point = center + k * side;
                    if (Region(point) == 0 || Region(point + step) != Region(point)) continue;
                    if (Region(point - side) != 0 || Region(point + side) != 0 ||
                        Region(point + step - side) != 0 || Region(point + step + side) != 0) continue;
                    entry = point;
                    return true;
                }
            }
            return false;
        }

        internal void Order(NativeArray<FormationSlotAssignment.Unit> units, float2 click,
            RectangularFormation formation, ref FixedList512Bytes<float2> slots,
            in FixedList128Bytes<DestinationKind> kinds, ref FixedList512Bytes<float> delays)
        {
            float2 center = default;
            for (int i = 0; i < units.Length; i++) center += units[i].Position;
            center /= units.Length;
            if (!NarrowEntry(center, click, out float2 entry)) return;
            int region = Region(entry);
            for (int i = 0; i < units.Length; i++)
                if (Region(units[i].Position) != region) return;

            var queue = new NativeArray<Rank>(units.Length, Allocator.Temp);
            var goals = new NativeArray<Rank>(units.Length, Allocator.Temp);
            int count = 0;
            for (int i = 0; i < units.Length; i++)
            {
                if (kinds[i] is DestinationKind.NoSpace or DestinationKind.InvalidStart) continue;
                queue[count] = new Rank { Index = i, Value = math.distancesq(units[i].Position, entry) };
                goals[count++] = new Rank { Index = i, Point = slots[i], Value = -math.dot(slots[i] - entry, formation.Forward) };
            }
            queue.GetSubArray(0, count).Sort();
            goals.GetSubArray(0, count).Sort();
            for (int rank = 0; rank < count; rank++)
            {
                int i = queue[rank].Index;
                if (kinds[i] == DestinationKind.Loose) slots[i] = goals[rank].Point;
                // Meter only initial submissions. Replanning and movement remain independent.
                delays[i] = rank * DepartureInterval;
            }
            goals.Dispose();
            queue.Dispose();
        }
    }
}