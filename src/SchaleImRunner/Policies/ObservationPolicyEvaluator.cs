using System.Numerics;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public static class ObservationPolicyEvaluator
{
    public static PolicyEvaluation Evaluate(PolicyPlan plan, ObservationBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Strategy switch
        {
            StrategyId.L06 => Evaluate<L06Strategy>(plan, bundle),
            StrategyId.L08 => Evaluate<L08Strategy>(plan, bundle),
            _ => ThrowHelper.ThrowIfInvalidOperation<PolicyEvaluation>(
                "Unsupported observation strategy."
            ),
        };
    }

    internal static PolicyEvaluation Evaluate<TStrategy>(PolicyPlan plan, ObservationBundle bundle)
        where TStrategy : struct
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (
            !(
                typeof(TStrategy) == typeof(L06Strategy) && plan.Strategy == StrategyId.L06
                || typeof(TStrategy) == typeof(L08Strategy) && plan.Strategy == StrategyId.L08
            )
        )
            ThrowHelper.ThrowIfInvalidOperation(
                "Observation strategy type does not match the plan."
            );
        ArgumentNullException.ThrowIfNull(bundle);
        if (
            plan.Mode is not (PolicyEvaluationMode.Observation or PolicyEvaluationMode.Runtime)
            || !Policy.SupportsObservation(plan.State, plan.Memory)
            || !bundle.Matches(plan.State)
        )
            ThrowHelper.ThrowIfInvalidOperation(
                "Observation bundle does not match this policy request."
            );

        ExactAnalysis parent = bundle.Parent;
        if (
            parent.Total == 0
            || parent.G == 0
            || (parent.G & ~plan.State.Unknown) != 0
            || parent.Hits.Length != Cells.Count
        )
            ThrowHelper.ThrowIfInvalidOperation(
                "Observation parent is not a valid search analysis."
            );

        Span<UInt128> hitScores = stackalloc UInt128[Cells.Count];
        hitScores.Clear();
        ulong cells;

        bool approximate = bundle.WasApproximate;
        if (bundle.HitChildren.Length != parent.Candidates.Length)
            ThrowHelper.ThrowIfInvalidOperation("Hit observation children are incomplete.");
        for (int index = 0; index < bundle.HitChildren.Length; index++)
        {
            HitObservation child = bundle.HitChildren[index];
            if (
                child.Placement != parent.Candidates[index].Placement
                || child.Summary.Total != parent.Candidates[index].Mass
                || child.Summary.WasApproximate != approximate
            )
                ThrowHelper.ThrowIfInvalidOperation(
                    "Observation children use inconsistent numeric profiles."
                );
            cells = child.Placement.Mask & parent.G;
            while (cells != 0)
            {
                int cell = BitOperations.TrailingZeroCount(cells);
                cells &= cells - 1;
                hitScores[cell] = checked(hitScores[cell] + child.Summary.BestHit);
            }
        }

        if (typeof(TStrategy) == typeof(L08Strategy))
        {
            cells = parent.G;
            while (cells != 0)
            {
                int cell = BitOperations.TrailingZeroCount(cells);
                cells &= cells - 1;
                hitScores[cell] = checked(2 * parent.Total - parent.Hits[cell] - hitScores[cell]);
            }
            ulong supplied = 0;
            foreach (MissObservation child in bundle.MissChildren)
            {
                int cell = child.Cell;
                if (
                    cell is < 0 or >= Cells.Count
                    || (parent.G & (1UL << cell)) == 0
                    || (supplied & (1UL << cell)) != 0
                    || parent.Hits[cell] >= parent.Total
                    || child.Summary.Total != parent.Total - parent.Hits[cell]
                    || child.Summary.WasApproximate != approximate
                )
                    ThrowHelper.ThrowIfInvalidOperation("Invalid miss observation child.");
                hitScores[cell] = checked(hitScores[cell] - child.Summary.BestHit);
                supplied |= 1UL << cell;
            }
            cells = parent.G;
            while (cells != 0)
            {
                int cell = BitOperations.TrailingZeroCount(cells);
                cells &= cells - 1;
                if (parent.Hits[cell] < parent.Total && (supplied & (1UL << cell)) == 0)
                    ThrowHelper.ThrowIfInvalidOperation("Possible miss child was not supplied.");
            }
        }

        UInt128 epsilon = approximate ? parent.Total / 100_000 : 0;
        UInt128 bestScore = 0,
            bestHits = 0;
        int best = -1;
        cells = parent.G;
        while (cells != 0)
        {
            int cell = BitOperations.TrailingZeroCount(cells);
            cells &= cells - 1;
            UInt128 hits = parent.Hits[cell];
            UInt128 score = hitScores[cell];
            int comparison = score.CompareTo(bestScore);
            if (
                approximate
                && best >= 0
                && (score >= bestScore ? score - bestScore : bestScore - score) <= epsilon
            )
                comparison = 0;
            bool improves =
                best < 0
                || (typeof(TStrategy) == typeof(L06Strategy) ? comparison > 0 : comparison < 0);
            if (improves || comparison == 0 && hits > bestHits)
            {
                // Tolerance is sequential: a hit tie-break also replaces the incumbent score.
                best = cell;
                bestScore = score;
                bestHits = hits;
            }
        }
        return new(plan, best, parent.G);
    }
}
