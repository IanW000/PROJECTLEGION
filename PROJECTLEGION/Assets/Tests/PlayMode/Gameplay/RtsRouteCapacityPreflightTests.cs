#if UNITY_EDITOR
using System;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed partial class RtsUnitNavigationTests
    {
        [TestCase(128, false)]
        [TestCase(129, false)]
        [TestCase(256, false)]
        [TestCase(128, true)]
        [TestCase(129, true)]
        [TestCase(256, true)]
        public void RouteCapacityBoundaryPreflight(int count, bool observe)
        {
            const int earlyRelease = 165;
            const int lateRelease = 260;
            const int steps = 285;
            const float spacing = 1.1f;
            using var rig = new Simulation(OpenGrid(96, 80, (_, _) => true), true);
            rig.Navigation.ObserveCapacity = observe;
            var units = new Entity[count];
            var starts = new float2[count];
            var occupiedGoals = new System.Collections.Generic.HashSet<int2>();
            for (int i = 0; i < count; i++)
            {
                starts[i] = new float2(30.5f + i % 16 * spacing, 10.5f + i / 16 * spacing);
                Assert.That(rig.Grid.TryWorldToCell(starts[i], out _), Is.True);
                units[i] = rig.Add(starts[i]);
                rig.Manager.SetComponentData(units[i], new UnitStats { MovementSpeed = 0 });
            }
            float2 destination = new float2(38.75f, 66.5f);
            rig.Command(new float3(destination.x, 0, destination.y), spacing);
            Assert.That(rig.Navigation.FlowEnabled, Is.False);
            var stopwatch = Stopwatch.StartNew();
            int peak = 0, pendingPeak = 0, largestWaiting = 0, firstFull = -1, timeout = -1;
            int endOwners = 0, endCapacity = 0, firstReused = -1, releasedSlot = -1, arrived = 0;
            int lastOwners = -1, lastCapacity = -1, lastPending = -1;
            ulong releasedVersion = 0;
            Entity oldest = Entity.Null;
            float minimumInitial = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            for (int j = 0; j < i; j++)
                minimumInitial = math.min(minimumInitial, math.distance(starts[i], starts[j]));
            Assert.That(minimumInitial, Is.GreaterThanOrEqualTo(.70f));

            for (int step = 0; step < steps; step++)
            {
                if (step == (count == 256 ? earlyRelease : lateRelease) && count > 128)
                {
                    long queueOrder = long.MaxValue;
                    int releaseIndex = -1;
                    for (int i = 0; i < count; i++)
                    {
                        var state = rig.State(units[i]);
                        if (rig.Navigation.OwnsRoute(state) && state.Slot == 0)
                        {
                            releaseIndex = i;
                            releasedSlot = state.Slot;
                            releasedVersion = state.SlotVersion;
                        }
                        if (!rig.Navigation.OwnsRoute(state) && state.QueueOrder < queueOrder)
                        {
                            oldest = units[i];
                            queueOrder = state.QueueOrder;
                        }
                    }
                    Assert.That(releaseIndex, Is.GreaterThanOrEqualTo(0));
                    Assert.That(oldest, Is.Not.EqualTo(Entity.Null));
                    TestContext.Out.WriteLine($"RELEASE count={count} step={step} oldestStatus={rig.State(oldest).Status} slot={releasedSlot} version={releasedVersion}");
                    rig.Manager.DestroyEntity(units[releaseIndex]);
                    units[releaseIndex] = Entity.Null;
                }

                rig.Step();
                int owners = 0, waiting = 0, capacity = 0;
                arrived = 0;
                for (int i = 0; i < units.Length; i++)
                {
                    Entity unit = units[i];
                    if (unit == Entity.Null) continue;
                    var nav = rig.State(unit);
                    if (step == 0)
                    {
                        Assert.That(nav.Command, Is.Not.Zero);
                        Assert.That(rig.Grid.TryWorldToCell(rig.Target(unit), out var goal), Is.True);
                        Assert.That(rig.Grid.AsReadOnly().IsWalkable(goal), Is.True);
                        Assert.That(occupiedGoals.Add(goal), Is.True);
                        Assert.That(rig.Grid.TryWorldToCell(starts[i], out var start), Is.True);
                        Assert.That(goal.Equals(start), Is.False);
                    }
                    if (rig.Navigation.OwnsRoute(nav)) owners++;
                    if (nav.Status == NavigationMoveStatus.CapacityExceeded) capacity++;
                    if (nav.Status is NavigationMoveStatus.Backpressure or NavigationMoveStatus.WaitingForPath &&
                        !rig.Navigation.OwnsRoute(nav)) waiting++;
                    if (nav.Status == NavigationMoveStatus.Arrived) arrived++;
                    Assert.That(rig.Position(unit), Is.EqualTo(starts[i]), "Stationary capacity fixture must not move.");
                }
                if (observe)
                {
                    var snapshot = rig.Navigation.Capacity;
                    Assert.That(snapshot.Owners, Is.EqualTo(owners));
                    Assert.That(snapshot.Owners + snapshot.FreeSlots, Is.EqualTo(128));
                    Assert.That(snapshot.Reservations, Is.EqualTo(rig.Navigation.PendingCount));
                    Assert.That(snapshot.Allocated - snapshot.Released, Is.EqualTo(owners));
                    Assert.That(snapshot.Timeouts, Is.EqualTo(capacity));
                    Assert.That(snapshot.Timeouts, Is.EqualTo(snapshot.AdmissionTimeouts + snapshot.SchedulerTimeouts +
                        snapshot.ResultTimeouts + snapshot.UnknownTimeouts));
                }
                peak = math.max(peak, owners);
                pendingPeak = math.max(pendingPeak, rig.Navigation.PendingCount);
                largestWaiting = math.max(largestWaiting, waiting);
                if (owners == 128 && firstFull < 0) firstFull = step;
                if (capacity > 0 && timeout < 0) timeout = step;
                if (oldest != Entity.Null && firstReused < 0 && rig.Navigation.OwnsRoute(rig.State(oldest)))
                {
                    firstReused = step;
                    Assert.That(rig.State(oldest).Slot, Is.EqualTo(releasedSlot));
                    Assert.That(rig.State(oldest).SlotVersion, Is.GreaterThan(releasedVersion));
                }
                if (step % 30 == 0 || owners != lastOwners || capacity != lastCapacity || rig.Navigation.PendingCount != lastPending)
                    TestContext.Out.WriteLine($"STEP count={count} step={step} owners={owners} pending={rig.Navigation.PendingCount} waiting={waiting} backpressure={rig.Navigation.Backpressure} timedOut={capacity} submitted={rig.Navigation.Submitted}");
                lastOwners = endOwners = owners;
                lastCapacity = endCapacity = capacity;
                lastPending = rig.Navigation.PendingCount;
                if (lastPending > 0) Thread.Sleep(1);
            }
            Assert.That(occupiedGoals.Count, Is.EqualTo(count));
            Assert.That(peak, Is.EqualTo(128));
            Assert.That(arrived, Is.Zero);
            if (count == 129)
            {
                Assert.That(timeout, Is.GreaterThanOrEqualTo(0));
                Assert.That(endCapacity, Is.EqualTo(1));
                Assert.That(firstReused, Is.EqualTo(-1));
            }
            if (count == 256)
            {
                Assert.That(firstReused, Is.GreaterThanOrEqualTo(earlyRelease));
                Assert.That(endCapacity, Is.EqualTo(127));
            }
            TestContext.Out.WriteLine(FormattableString.Invariant($"RESULT R{count} participants={count} distinctGoalCells={occupiedGoals.Count} peakOwners={peak} endOwners={endOwners} peakPending={pendingPeak} peakWaiting={largestWaiting} firstFull={firstFull} firstTimeout={timeout} timedOut={endCapacity} reusedStep={firstReused} submitted={rig.Navigation.Submitted} arrived={arrived} minSeparation={minimumInitial:F6} wallSeconds={stopwatch.Elapsed.TotalSeconds:F4} simulationSteps={steps}"));
        }
    }
}
#endif
