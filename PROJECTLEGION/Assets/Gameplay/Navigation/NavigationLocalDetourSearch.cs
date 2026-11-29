using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace ProjectLegion.Gameplay
{
    internal enum LocalDetourOutcome : byte
    {
        None, Found, NoReattach, NoFeasiblePath, BudgetExceeded, SnapshotUnavailable, QueueFull, WorkerBusy, PathBlocked
    }

    internal enum NavigationRecoveryGoal : byte
    {
        GlobalRouteReattach, FinalApproachHandoff
    }

    internal static class NavigationLocalDetourSearch
    {
        internal const int ExpansionLimit = 256;
        private const float FinalHandoffRadius = .55f;
        private const int FinalConnectionSteps = 48;
        internal const int PathLimit = 24;
        internal const int Extent = 12;
        internal const float Spacing = .2f;
        internal const int NeighborLimit = 64;
        internal const int RouteLookAhead = 7;
        private const int Width = Extent * 2 + 1;
        private const int SampleCount = Width * Width;
        private const int StartIndex = Extent * Width + Extent;
        internal const float OccupancyRadius = Extent * Spacing * 1.4142136f + .1f;

        internal struct Result
        {
            internal FixedList512Bytes<float2> Path;
            internal LocalDetourOutcome Outcome;
            internal int Expanded;
        }

        internal sealed class Workspace : System.IDisposable
        {
            internal static long PayloadBytes => NeighborLimit * UnsafeUtility.SizeOf<float2>() +
                SampleCount * (2 * sizeof(float) + sizeof(double) + sizeof(int) + sizeof(byte)) +
                sizeof(int) + UnsafeUtility.SizeOf<Result>();

            private NativeArray<float2> _neighbors = new NativeArray<float2>(NeighborLimit, Allocator.Persistent);
            private NativeArray<float> _weights = new NativeArray<float>(SampleCount, Allocator.Persistent);
            private NativeArray<float> _heuristic = new NativeArray<float>(SampleCount, Allocator.Persistent);
            private NativeArray<double> _costs = new NativeArray<double>(SampleCount, Allocator.Persistent);
            private NativeArray<int> _parents = new NativeArray<int>(SampleCount, Allocator.Persistent);
            private NativeArray<byte> _closed = new NativeArray<byte>(SampleCount, Allocator.Persistent);
            private NativeReference<int> _neighborCount = new NativeReference<int>(Allocator.Persistent);
            private NativeReference<Result> _result = new NativeReference<Result>(Allocator.Persistent);
            private JobHandle _job;

            internal bool IsCompleted => _job.IsCompleted;

            internal void Schedule(NavigationGrid graph, UnitSpatialGridSystem.Snapshot snapshot, Entity unit,
                float2 position, float diameter, FixedList128Bytes<int2> route, float2 destination, bool finalInWindow, NavigationRecoveryGoal endpoint = NavigationRecoveryGoal.GlobalRouteReattach,
                NavigationMovementConstraint finalConstraint = default)
            {
                // Copy the local intra-cell weights. Directed inter-cell weights come from the read-only graph.
                int2 previousCell = new int2(int.MinValue);
                float weight = 0;
                for (int sample = 0; sample < SampleCount; sample++)
                {
                    float2 p = SamplePoint(position, sample);
                    if (graph.TryWorldToCell(p, out var cell) && !cell.Equals(previousCell))
                    {
                        weight = graph.TryGetNode(cell, out var node) ? node.TraversalCost : 0;
                        previousCell = cell;
                    }
                    _weights[sample] = weight;
                }
                var capture = new CaptureOccupancyJob
                {
                    Grid = snapshot.Grid, Unit = unit, Origin = position, Radius = OccupancyRadius + diameter,
                    Neighbors = _neighbors, Count = _neighborCount
                }.Schedule(snapshot.Build);
                snapshot.RegisterReader(capture);
                _job = new SearchJob
                {
                    Graph = graph.AsReadOnly(), GridOrigin = graph.Origin, CellSize = graph.CellSize,
                    Start = position, Diameter = diameter, Route = route, Destination = destination,
                    FinalInWindow = finalInWindow, Endpoint = endpoint, FinalConstraint = finalConstraint,
                    Neighbors = _neighbors, NeighborCount = _neighborCount,
                    Weights = _weights, Heuristic = _heuristic, Costs = _costs,
                    Parents = _parents, Closed = _closed, Output = _result
                }.Schedule(capture);
                graph.RegisterReader(_job);
            }

            internal Result Collect()
            {
                _job.Complete();
                return _result.Value;
            }

            public void Dispose()
            {
                _job.Complete();
                _neighbors.Dispose();
                _weights.Dispose();
                _heuristic.Dispose();
                _costs.Dispose();
                _parents.Dispose();
                _closed.Dispose();
                _neighborCount.Dispose();
                _result.Dispose();
            }
        }

        private static float2 SamplePoint(float2 start, int index) =>
            start + new float2(index % Width - Extent, index / Width - Extent) * Spacing;

        [BurstCompile]
        private struct CaptureOccupancyJob : IJob
        {
            internal SpatialGrid Grid;
            internal Entity Unit;
            internal float2 Origin;
            internal float Radius;
            internal NativeArray<float2> Neighbors;
            internal NativeReference<int> Count;

            public void Execute()
            {
                if (!Grid.TryQuery(Origin, Radius, Unit, out var entries))
                {
                    Count.Value = -1;
                    return;
                }
                int count = 0;
                while (entries.MoveNext(out var entry))
                {
                    if (count == Neighbors.Length)
                    {
                        Count.Value = -1;
                        return;
                    }
                    Neighbors[count++] = entry.PositionXZ;
                }
                Count.Value = count;
            }
        }

        [BurstCompile]
        private struct SearchJob : IJob
        {
            private static readonly ProfilerMarker SearchMarker = new ProfilerMarker("RTS.Recovery.LocalSearch");
            private static readonly ProfilerMarker FinalSearchMarker = new ProfilerMarker("RTS.Recovery.FinalLocalSearch");
            [ReadOnly] internal NavigationGraphView Graph;
            internal float2 GridOrigin, Start, Destination;
            internal float CellSize, Diameter;
            internal FixedList128Bytes<int2> Route;
            internal bool FinalInWindow;
            internal NavigationRecoveryGoal Endpoint;
            internal NavigationMovementConstraint FinalConstraint;
            [ReadOnly] internal NativeArray<float2> Neighbors;
            [ReadOnly] internal NativeReference<int> NeighborCount;
            [ReadOnly] internal NativeArray<float> Weights;
            internal NativeArray<float> Heuristic;
            internal NativeArray<double> Costs;
            internal NativeArray<int> Parents;
            internal NativeArray<byte> Closed;
            internal NativeReference<Result> Output;

            public void Execute()
            {
                using var marker = Endpoint == NavigationRecoveryGoal.FinalApproachHandoff
                    ? FinalSearchMarker.Auto() : SearchMarker.Auto();
                Output.Value = Search();
            }

            private Result Search()
            {
                Result result = default;
                if (NeighborCount.Value < 0)
                {
                    result.Outcome = LocalDetourOutcome.SnapshotUnavailable;
                    return result;
                }

                if (!Graph.IsWalkable(Cell(Start)))
                {
                    result.Outcome = LocalDetourOutcome.NoFeasiblePath;
                    return result;
                }

                for (int index = 0; index < SampleCount; index++)
                {
                    Costs[index] = double.PositiveInfinity;
                    Parents[index] = -1;
                    Closed[index] = 0;
                    Heuristic[index] = GoalDistance(Point(index));
                }
                Costs[StartIndex] = 0;
                bool pathLimitReached = false;
                while (result.Expanded < ExpansionLimit)
                {
                    int best = -1;
                    double lowest = double.PositiveInfinity;
                    for (int index = 0; index < SampleCount; index++)
                    {
                        if (Closed[index] != 0 || !math.isfinite(Costs[index]))
                            continue;
                        double priority = Costs[index] + Heuristic[index];
                        if (priority < lowest)
                        {
                            lowest = priority;
                            best = index;
                        }
                    }

                    if (best < 0)
                    {
                        result.Outcome = pathLimitReached ? LocalDetourOutcome.BudgetExceeded :
                            result.Expanded <= 1 ? LocalDetourOutcome.NoFeasiblePath : LocalDetourOutcome.NoReattach;
                        return result;
                    }

                    Closed[best] = 1;
                    result.Expanded++;
                    float2 point = Point(best);
                    if (best != StartIndex && CanJoin(point))
                    {
                        result.Path.Clear();
                        for (int node = best; node != StartIndex && result.Path.Length <= PathLimit; node = Parents[node])
                            result.Path.Add(Point(node));
                        if (result.Path.Length <= PathLimit)
                        {
                            Reverse(ref result.Path);
                            result.Outcome = LocalDetourOutcome.Found;
                            return result;
                        }
                        result.Path.Clear();
                        pathLimitReached = true;
                    }

                    for (int direction = 0; direction < 8; direction++)
                    {
                        int2 sample = new int2(best % Width, best / Width) + NavigationGrid.Offset(direction);
                        if (math.any(sample < 0 | sample >= Width))
                            continue;
                        int next = sample.x + sample.y * Width;
                        if (Closed[next] != 0)
                            continue;
                        float2 end = Point(next);
                        if (Endpoint == NavigationRecoveryGoal.FinalApproachHandoff && math.distancesq(end, Destination) <= 1e-6f) continue;
                        // Even the shortest possible pair of sample sequences cannot fit in storage.
                        if (math.cmax(math.abs(sample - Extent)) * Spacing + GoalDistance(end, true) >
                            PathLimit * Spacing + .00001f)
                            continue;
                        if (!TryCost(best, point, end, out double weight))
                            continue;
                        double cost = Costs[best] + math.distance(point, end) * weight;
                        if (cost >= Costs[next] || !SegmentClear(point, end))
                            continue;

                        Costs[next] = cost;
                        Parents[next] = best;
                    }
                }

                result.Outcome = LocalDetourOutcome.BudgetExceeded;
                return result;
            }

            private static void Reverse(ref FixedList512Bytes<float2> points)
            {
                for (int left = 0, right = points.Length - 1; left < right; left++, right--)
                {
                    float2 point = points[left];
                    points[left] = points[right];
                    points[right] = point;
                }
            }

            private int2 Cell(float2 p) => (int2)math.floor(((double2)p - GridOrigin) / CellSize);
            private float2 Center(int2 cell) => GridOrigin + ((float2)cell + .5f) * CellSize;
            private float2 Point(int index) => SamplePoint(Start, index);

            private float GoalDistance(float2 point, bool diagonalDistance = false)
            {
                if (Endpoint == NavigationRecoveryGoal.FinalApproachHandoff)
                {
                    float2 offset = math.abs(point - Destination);
                    return math.max(0, (diagonalDistance ? math.cmax(offset) : math.length(offset)) - FinalHandoffRadius);
                }
                float best = float.PositiveInfinity;
                for (int index = 1; index < Route.Length; index++)
                {
                    float2 outside = math.max(float2.zero, math.abs(point - Center(Route[index])) - CellSize * .5f);
                    best = math.min(best, diagonalDistance ? math.cmax(outside) : math.length(outside));
                }
                return best;
            }

            private bool TryCost(int sample, float2 from, float2 to, out double weight)
            {
                int2 start = Cell(from), end = Cell(to);
                weight = 0;
                if (!Graph.IsWalkable(start) || !Graph.IsWalkable(end))
                    return false;
                int index = Graph.Index(start);
                if (start.Equals(end))
                {
                    weight = Weights[sample];
                    return true;
                }

                int2 offset = end - start;
                for (int direction = 0; direction < 8; direction++)
                    if (NavigationGrid.Offset(direction).Equals(offset) &&
                        Graph.TryGetNeighbor(index, direction, out _, out double cost))
                    {
                        weight = cost / (CellSize * math.length((float2)offset));
                        return true;
                    }
                return false;
            }

            private bool CanJoin(float2 point)
            {
                if (Endpoint == NavigationRecoveryGoal.FinalApproachHandoff)
                {
                    float distance = math.distance(point, Destination);
                    return distance > .002f && distance <= FinalHandoffRadius &&
                        FinalConstraint.Allows(point, Destination) && SegmentClear(point, Destination, FinalConnectionSteps, false);
                }
                int2 cell = Cell(point);
                for (int index = Route.Length - 2; index > 0; index--)
                {
                    if (!cell.Equals(Route[index]) && !cell.Equals(Route[index + 1]))
                        continue;
                    var constraint = NavigationMovementConstraint.Create(Graph, GridOrigin, CellSize,
                        Route[index], Route[index + 1], 1);
                    float2 aim = FinalInWindow && index + 2 == Route.Length ? Destination : Center(Route[index + 1]);
                    float2 step = LocalAvoidance.ClampLength(aim - point, UnitNavigationRecoverySystem.StepLimit);
                    if (math.distancesq(point, Destination) > 1e-6f && constraint.Allows(point, aim) &&
                        (math.lengthsq(step) < 1e-9f || math.lengthsq(ClipOccupancy(point, step)) >= .000025f))
                        return true;
                }
                return false;
            }

            private bool SegmentClear(float2 from, float2 to, int maxSteps = 16, bool checkEdge = true)
            {
                var constraint = NavigationMovementConstraint.Create(Graph, GridOrigin, CellSize, Cell(from), Cell(to), 0);
                if (checkEdge && !constraint.Allows(from, to))
                    return false;

                float2 step = to - from;
                float length = math.lengthsq(step);
                float diameterSquared = Diameter * Diameter;
                int count = NeighborCount.Value;
                for (int index = 0; index < count; index++)
                {
                    float2 offset = from - Neighbors[index];
                    float along = math.dot(offset, step);
                    float closest = length > 0f ? math.saturate(-along / length) : 0f;
                    if (math.lengthsq(offset + step * closest) < diameterSquared &&
                        !(length > 0 && along >= 0 && math.lengthsq(offset) < diameterSquared))
                        return false;
                }

                for (int index = 0; index < 16 && math.distancesq(from, to) >= 1e-9f; index++)
                {
                    float2 allowed = ClipOccupancy(from,
                        LocalAvoidance.ClampLength(to - from, UnitNavigationRecoverySystem.StepLimit));
                    if (math.lengthsq(allowed) < 1e-9f)
                        break;
                    from += allowed;
                }
                return math.distancesq(from, to) < 1e-8f;
            }

            private float2 ClipOccupancy(float2 point, float2 step)
            {
                double fraction = 1;
                int count = NeighborCount.Value;
                for (int index = 0; index < count; index++)
                {
                    double2 offset = (double2)point - Neighbors[index];
                    double distance = math.length(offset);
                    if (distance <= 0)
                        continue;
                    double approach = -math.dot(offset, (double2)step) / distance;
                    if (approach > 0)
                        fraction = math.min(fraction, math.max(0, distance - Diameter) / (2 * approach));
                }
                return step * (float)fraction;
            }
        }
    }
}
