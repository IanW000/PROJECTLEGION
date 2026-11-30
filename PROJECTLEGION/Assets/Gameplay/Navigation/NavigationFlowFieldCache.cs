using System;
using Unity.Jobs;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay
{
    internal enum FlowFieldStatus : byte
    {
        Invalidated, Queued, Building, Ready, Failed, Retiring, Capacity
    }

    internal readonly struct FlowFieldHandle
    {
        internal readonly int Slot;
        internal readonly ulong Version;

        internal FlowFieldHandle(int slot, ulong version)
        {
            Slot = slot;
            Version = version;
        }
    }

    internal sealed class NavigationFlowFieldCache : IDisposable
    {
        internal const long Budget = 16L * 1024 * 1024;
        private const int FieldLimit = 8;
        private const int QueueLimit = 32;

        private struct Entry
        {
            internal FlowFieldStatus Status;
            internal NavigationGrid Grid;
            internal int2 Goal;
            internal ulong Version;
            internal int References;
            internal long Order, LastUse, Bytes;
            internal NavigationFlowField Field;
            internal JobHandle Retirement;
        }

        private readonly Entry[] _entries = new Entry[FieldLimit + QueueLimit];
        private NavigationFlowFieldBuilder _builder;
        private int _workspaceNodes, _building = -1;
        private long _clock, _outputBytes;
        private NavigationGrid _grid;
        internal int Builds { get; private set; }
        internal long PayloadBytes => _outputBytes + (_builder?.PayloadBytes ?? 0);
        internal long PeakPayloadBytes { get; private set; }

        internal void SetGrid(NavigationGrid grid)
        {
            if (ReferenceEquals(grid, _grid)) return;
            _grid = grid;
            for (int i = 0; i < _entries.Length; i++)
            {
                ref var entry = ref _entries[i];
                if (entry.Status == FlowFieldStatus.Ready) Retire(ref entry);
                else if (entry.Status is FlowFieldStatus.Queued or FlowFieldStatus.Failed)
                    Clear(ref entry);
                else if (entry.Status == FlowFieldStatus.Building)
                    entry.Grid = null;
            }
        }

        internal FlowFieldStatus Acquire(int2 goal, out FlowFieldHandle handle)
        {
            handle = default;
            if (_grid is not { AcceptsQueries: true }) return FlowFieldStatus.Invalidated;
            if (!_grid.TryGetNode(goal, out var node) || !node.Walkable) return FlowFieldStatus.Failed;
            int count = _grid.Size.x * _grid.Size.y;
            if (NavigationFlowFieldBuilder.WorkspaceBytes(count) + (long)count * NavigationFlowField.BytesPerNode > Budget)
                return FlowFieldStatus.Capacity;
            int free = -1, queued = 0;
            for (int i = 0; i < _entries.Length; i++)
            {
                ref var entry = ref _entries[i];
                if (entry.Status == FlowFieldStatus.Invalidated)
                    free = i;
                else if (entry.Status == FlowFieldStatus.Queued)
                    queued++;
                if ((entry.Status is FlowFieldStatus.Queued or FlowFieldStatus.Building or FlowFieldStatus.Ready or FlowFieldStatus.Failed) &&
                    ReferenceEquals(entry.Grid, _grid) && entry.Goal.Equals(goal))
                {
                    entry.References++;
                    entry.LastUse = ++_clock;
                    handle = new FlowFieldHandle(i, entry.Version);
                    return entry.Status;
                }
            }
            if (free < 0 || queued == QueueLimit) return FlowFieldStatus.Capacity;
            ref var selected = ref _entries[free];
            selected.Grid = _grid;
            selected.Goal = goal;
            selected.Status = FlowFieldStatus.Queued;
            selected.References = 1;
            selected.Order = selected.LastUse = ++_clock;
            selected.Version++;
            handle = new FlowFieldHandle(free, selected.Version);
            return selected.Status;
        }

        internal FlowFieldStatus TryGetReady(FlowFieldHandle handle, out NavigationFlowView view)
        {
            view = default;
            if (!Owns(handle)) return FlowFieldStatus.Invalidated;
            ref var entry = ref _entries[handle.Slot];
            if (!ReferenceEquals(entry.Grid, _grid) || _grid is not { AcceptsQueries: true })
                return FlowFieldStatus.Invalidated;
            if (entry.Status == FlowFieldStatus.Ready && !entry.Field.TryGetView(_grid, out view))
                return FlowFieldStatus.Invalidated;
            return entry.Status;
        }

        internal bool RegisterReader(FlowFieldHandle handle, JobHandle reader)
        {
            if (TryGetReady(handle, out _) != FlowFieldStatus.Ready) return false;
            _entries[handle.Slot].Field.RegisterReader(_grid, reader);
            return true;
        }

        internal int References(FlowFieldHandle handle) => Owns(handle) ? _entries[handle.Slot].References : 0;

        // Reconcile references against the current ECS query. Replaced commands and destroyed
        // entities may disappear without a chance to release their previous component state.
        internal void BeginConsumers()
        {
            for (int i = 0; i < _entries.Length; i++) _entries[i].References = 0;
        }

        internal void Keep(FlowFieldHandle handle)
        {
            if (!Owns(handle)) return;
            ref var entry = ref _entries[handle.Slot];
            entry.References++;
            entry.LastUse = ++_clock;
        }

        internal void EndConsumers()
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                ref var entry = ref _entries[i];
                if (entry.References == 0 && entry.Status is FlowFieldStatus.Queued or FlowFieldStatus.Failed)
                    Clear(ref entry);
            }
        }

        internal void Release(FlowFieldHandle handle)
        {
            if (!Owns(handle)) return;
            ref var entry = ref _entries[handle.Slot];
            if (entry.References == 0) return;
            entry.References--;
            entry.LastUse = ++_clock;
            if (entry.References == 0 && entry.Status is FlowFieldStatus.Queued or FlowFieldStatus.Failed)
                Clear(ref entry);
        }

        private bool Owns(FlowFieldHandle handle) => handle.Version != 0 && (uint)handle.Slot < (uint)_entries.Length &&
            _entries[handle.Slot].Version == handle.Version &&
            _entries[handle.Slot].Status is not (FlowFieldStatus.Invalidated or FlowFieldStatus.Retiring);

        internal void Tick()
        {
            int queued = -1, oldest = -1, resident = 0;
            if (_building >= 0 && _builder.TryFinish(_entries[_building].Grid, out var result, out var field))
            {
                ref var entry = ref _entries[_building];
                if (result == NavigationFlowBuildStatus.Success)
                {
                    entry.Field = field;
                    entry.Status = FlowFieldStatus.Ready;
                }
                else
                {
                    _outputBytes -= entry.Bytes;
                    entry.Bytes = 0;
                    if (result == NavigationFlowBuildStatus.Invalidated || entry.References == 0) Clear(ref entry);
                    else entry.Status = FlowFieldStatus.Failed;
                }
                _building = -1;
            }
            for (int i = 0; i < _entries.Length; i++)
            {
                ref var entry = ref _entries[i];
                if (entry.Status == FlowFieldStatus.Retiring && entry.Retirement.IsCompleted)
                {
                    entry.Retirement.Complete();
                    _outputBytes -= entry.Bytes;
                    Clear(ref entry);
                }
                if (entry.Status == FlowFieldStatus.Queued &&
                    (queued < 0 || entry.Order < _entries[queued].Order))
                    queued = i;
                if (entry.Status is FlowFieldStatus.Ready or FlowFieldStatus.Retiring) resident++;
                if (entry.Status == FlowFieldStatus.Ready && entry.References == 0 &&
                    (oldest < 0 || entry.LastUse < _entries[oldest].LastUse))
                    oldest = i;
            }

            if (_grid == null && _building < 0 && _builder != null)
            {
                _builder.Dispose();
                _builder = null;
                _workspaceNodes = 0;
            }
            if (_building >= 0 || queued < 0 || _grid is not { AcceptsQueries: true }) return;
            int nodes = _grid.Size.x * _grid.Size.y;
            long workspace = NavigationFlowFieldBuilder.WorkspaceBytes(nodes);
            long bytes = (long)nodes * NavigationFlowField.BytesPerNode;
            if (resident >= FieldLimit || _outputBytes + workspace + bytes > Budget)
            {
                if (oldest >= 0) Retire(ref _entries[oldest]);
                return;
            }
            if (_workspaceNodes != nodes)
            {
                _builder?.Dispose();
                _builder = new NavigationFlowFieldBuilder(nodes);
                _workspaceNodes = nodes;
            }
            ref var next = ref _entries[queued];
            if (_builder.Begin(_grid, next.Goal, true) != NavigationFlowBuildStatus.Success)
            {
                next.Status = FlowFieldStatus.Failed;
                return;
            }
            next.Status = FlowFieldStatus.Building;
            next.Bytes = bytes;
            _building = queued;
            _outputBytes += bytes;
            PeakPayloadBytes = Math.Max(PeakPayloadBytes, PayloadBytes);
            Builds++;
        }

        private static void Clear(ref Entry entry)
        {
            ulong version = entry.Version;
            entry = default;
            entry.Version = version;
        }

        private static void Retire(ref Entry entry)
        {
            entry.Retirement = entry.Field.Retire();
            entry.Field = null;
            entry.References = 0;
            entry.Status = FlowFieldStatus.Retiring;
        }

        public void Dispose()
        {
            _builder?.Dispose();
            _builder = null;
            for (int i = 0; i < _entries.Length; i++)
            {
                _entries[i].Field?.Dispose();
                _entries[i].Retirement.Complete();
                Clear(ref _entries[i]);
            }
            _grid = null;
            _building = -1;
            _workspaceNodes = 0;
            _outputBytes = 0;
        }
    }
}
