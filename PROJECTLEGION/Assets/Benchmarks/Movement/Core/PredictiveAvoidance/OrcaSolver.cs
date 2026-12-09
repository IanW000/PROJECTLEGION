using Unity.Collections;
using Unity.Mathematics;

namespace ProjectLegion.Benchmarks.Orca
{
    /// <summary>Finite-horizon reciprocal n-body avoidance in XZ, following van den Berg et al.
    /// Caller owns the immutable neighbor array and exclusive scratch. Only Solved certifies feasibility
    /// within VelocityTolerance. Cooperative pairs share responsibility equally; locked neighbors take none.
    /// </summary>
    public static class OrcaSolver
    {
        public const float MaxCoordinate = 10000, MaxSpeed = 100, MaxRadius = 100;
        public const float MinRadius = .001f, MinTime = .001f, MaxTime = 60;
        private const double ParallelTolerance = 1e-12;
        private const double FloatSpacingAtOne = 1.1920928955078125e-7;

        public static double VelocityTolerance(float maxSpeed) => 2e-7 * math.max(1d, maxSpeed);

        public static OrcaSolveResult Solve(in OrcaAgentInput agent, NativeArray<OrcaAgentInput>.ReadOnly neighbors,
            in OrcaSolveSettings settings, NativeArray<OrcaConstraint> scratch)
        {
            if (!Valid(agent, settings.Epoch) || !ValidTime(settings.DeltaTime) ||
                !ValidTime(settings.TimeHorizon) || settings.DeltaTime > settings.TimeHorizon || settings.ConstraintBudget < 0)
                return Failure(OrcaSolveStatus.InvalidInput);
            if (!settings.CompleteNeighborhood || neighbors.Length > settings.ConstraintBudget)
                return Failure(OrcaSolveStatus.IncompleteNeighborhood);
            if (agent.Movement == OrcaMovement.Cooperative && neighbors.Length > scratch.Length)
                return Failure(OrcaSolveStatus.ScratchCapacityExceeded);

            ulong overlapping = 0;
            for (int i = 0; i < neighbors.Length; i++)
            {
                var other = neighbors[i];
                if (!Valid(other, settings.Epoch) || other.Id == agent.Id)
                    return Failure(OrcaSolveStatus.InvalidInput);
                double2 p = (double2)other.Position - agent.Position;
                double radius = (double)agent.Radius + other.Radius;
                if (math.lengthsq(p) < radius * radius && (overlapping == 0 || other.Id < overlapping))
                    overlapping = other.Id;
                if (agent.Movement == OrcaMovement.Cooperative && overlapping == 0)
                {
                    // Reserve room for float velocity conversion and both endpoints' multiply/add
                    // during the caller's one-tick integration. Never classify this guard band as penetration.
                    double scale = math.max(1d, math.max(math.cmax(math.abs(agent.Position)),
                        math.cmax(math.abs(other.Position))) + math.max(agent.MaxSpeed, other.MaxSpeed) * (double)settings.DeltaTime);
                    double protectedRadius = math.min(math.length(p), radius + 4 * FloatSpacingAtOne * scale);
                    scratch[i] = BuildConstraint(agent, other, p, protectedRadius, settings.TimeHorizon);
                }
            }
            if (overlapping != 0) return Failure(OrcaSolveStatus.InitialOverlap, neighbor: overlapping);
            if (agent.Movement == OrcaMovement.Locked) return Failure(OrcaSolveStatus.Locked);

            // Insertion sort fixes the active-set order, with an explicit O(K²) worst-case bound.
            for (int i = 1; i < neighbors.Length; i++)
            {
                var next = scratch[i];
                int j = i;
                while (j > 0 && scratch[j - 1].NeighborId > next.NeighborId)
                {
                    scratch[j] = scratch[j - 1];
                    j--;
                }
                scratch[j] = next;
            }
            for (int i = 1; i < neighbors.Length; i++)
                if (scratch[i - 1].NeighborId == scratch[i].NeighborId)
                    return Failure(OrcaSolveStatus.InvalidInput);

            return Optimize(agent.PreferredVelocity, agent.MaxSpeed, scratch, neighbors.Length);
        }

        private static OrcaConstraint BuildConstraint(in OrcaAgentInput agent, in OrcaAgentInput other,
            double2 p, double radius, double horizon)
        {
            double2 v = (double2)agent.Velocity - other.Velocity;
            double pSquared = math.lengthsq(p);
            double2 w = v - p / horizon;
            double projection = math.dot(w, p);
            double2 normal;
            double2 correction;
            if (projection < 0 && projection * projection > radius * radius * math.lengthsq(w))
            {
                // Projection on the circular cap of the truncated velocity obstacle.
                double length = math.length(w);
                normal = w / length;
                correction = (radius / horizon - length) * normal;
            }
            else
            {
                // Projection on a cone leg. The tie selects the same oriented side in
                // relative coordinates; exchanging agents negates the leg and repair.
                double leg = math.sqrt(math.max(0, pSquared - radius * radius));
                double2 perpendicular = new double2(-p.y, p.x);
                double2 tangent = Cross(p, w) >= 0
                    ? (leg * p + radius * perpendicular) / pSquared
                    : (-leg * p + radius * perpendicular) / pSquared;
                normal = new double2(-tangent.y, tangent.x);
                correction = math.dot(v, tangent) * tangent - v;
            }
            return new OrcaConstraint
            {
                NeighborId = other.Id, Normal = normal,
                Point = (double2)agent.Velocity + (other.Movement == OrcaMovement.Locked ? 1d : .5d) * correction
            };
        }

        private static OrcaSolveResult Optimize(double2 preferred, float maxSpeed,
            NativeArray<OrcaConstraint> constraints, int count)
        {
            double speedSquared = (double)maxSpeed * maxSpeed;
            double preferredSquared = math.lengthsq(preferred);
            var candidate = preferredSquared > speedSquared ? preferred * (maxSpeed / math.sqrt(preferredSquared)) : preferred;
            double tolerance = VelocityTolerance(maxSpeed);
            for (int i = 0; i < count; i++)
            {
                var active = constraints[i];
                double deficit = math.dot(active.Point - candidate, active.Normal);
                if (deficit <= ParallelTolerance) continue;

                // The optimum of the newly constrained problem is on this boundary.
                double offset = math.dot(active.Point, active.Normal);
                double2 origin = offset * active.Normal;
                double2 tangent = new double2(-active.Normal.y, active.Normal.x);
                double remainder = speedSquared - offset * offset;
                if (remainder < -ParallelTolerance)
                    return Failure(OrcaSolveStatus.Infeasible, count, deficit, active.NeighborId);
                double high = math.sqrt(math.max(0, remainder));
                double low = -high;
                for (int j = 0; j < i; j++)
                {
                    var previous = constraints[j];
                    double slope = math.dot(previous.Normal, tangent);
                    double intercept = math.dot(previous.Point - origin, previous.Normal);
                    if (math.abs(slope) <= ParallelTolerance)
                    {
                        if (intercept > tolerance)
                            return Failure(OrcaSolveStatus.Infeasible, count, intercept, previous.NeighborId);
                        continue;
                    }
                    double crossing = intercept / slope;
                    if (slope > 0) low = math.max(low, crossing);
                    else high = math.min(high, crossing);
                }
                if (low > high + tolerance)
                    return Failure(OrcaSolveStatus.Infeasible, count, low - high, active.NeighborId);
                candidate = origin + tangent * math.clamp(math.dot(preferred - origin, tangent), math.min(low, high), high);
            }

            float2 output = (float2)candidate;
            double residual = math.max(0, math.length((double2)output) - maxSpeed);
            ulong blocker = 0;
            for (int i = 0; i < count; i++)
            {
                var c = constraints[i];
                double violation = math.dot(c.Point - (double2)output, c.Normal);
                if (violation <= residual) continue;
                residual = violation;
                blocker = c.NeighborId;
            }
            if (!math.all(math.isfinite(output)) || residual > tolerance)
                return Failure(OrcaSolveStatus.Infeasible, count, residual, blocker);

            return new OrcaSolveResult
            {
                Status = OrcaSolveStatus.Solved, Velocity = output, ConstraintCount = count, MaxResidual = residual
            };
        }

        // Independent from constraint construction and optimization. Sweeps constant velocities over [0, horizon].
        // Callers validate finite inputs and a nonnegative horizon before invoking this metric.
        public static double MinimumSeparationSquared(double2 relativePosition, double2 relativeVelocity, double horizon)
        {
            double speedSquared = math.lengthsq(relativeVelocity);
            double closest = speedSquared == 0 ? 0 :
                math.clamp(math.dot(relativePosition, relativeVelocity) / speedSquared, 0, horizon);
            return math.lengthsq(relativePosition - closest * relativeVelocity);
        }

        private static bool Valid(in OrcaAgentInput agent, ulong epoch) =>
            agent.Id != 0 && agent.Epoch == epoch && math.all(math.isfinite(agent.Position)) &&
            math.cmax(math.abs(agent.Position)) <= MaxCoordinate && math.all(math.isfinite(agent.Velocity)) &&
            math.all(math.isfinite(agent.PreferredVelocity)) && math.cmax(math.abs(agent.PreferredVelocity)) <= MaxSpeed &&
            agent.MaxSpeed >= 0 && agent.MaxSpeed <= MaxSpeed && agent.Radius >= MinRadius && agent.Radius <= MaxRadius &&
            (agent.Movement == OrcaMovement.Locked ? math.all(agent.Velocity == 0) :
                agent.Movement == OrcaMovement.Cooperative &&
                math.length((double2)agent.Velocity) <= agent.MaxSpeed + VelocityTolerance(agent.MaxSpeed));

        private static bool ValidTime(float time) => time >= MinTime && time <= MaxTime;
        private static double Cross(double2 a, double2 b) => a.x * b.y - a.y * b.x;
        private static OrcaSolveResult Failure(OrcaSolveStatus status, int count = 0, double residual = 0, ulong neighbor = 0) =>
            new OrcaSolveResult { Status = status, ConstraintCount = count, MaxResidual = residual, BlockingNeighbor = neighbor };
    }
}
