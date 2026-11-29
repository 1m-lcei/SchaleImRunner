using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public sealed partial class ReferencePolicyEvaluator
{
    private sealed partial class EvaluationContext
    {
        public int[] PlanOrder(PublicState root)
        {
            Span<int> original = stackalloc int[Cells.Count];
            int originalCount = 0;
            PublicState state = root;
            while (true)
            {
                ExactAnalysis analysis = Analyze(state);
                int cell = P01(state, analysis);
                original[originalCount++] = cell;
                if (analysis.Hits[cell] == analysis.Total)
                    break;
                state = state.Observe(cell, null);
            }
            ReadOnlySpan<int> q = original[..originalCount];
            Span<int> bestEffective = stackalloc int[Cells.Count];
            UInt128 baseline = ScoreOrder(root, q, bestEffective, out int bestCount);
            UInt128 best = baseline;
            int[] bestOrder = q.ToArray();
            ExactAnalysis parent = Analyze(root);
            Span<int> workspace = stackalloc int[Cells.Count + 1];
            Span<int> effective = stackalloc int[Cells.Count];
            foreach (int cell in Cells.Indices(parent.G))
                for (int position = 0; position < q.Length; position++)
                {
                    token.ThrowIfCancellationRequested();
                    int length = q.Length + (q.Contains(cell) ? 0 : 1);
                    Span<int> order = workspace[..length];
                    q[..position].CopyTo(order);
                    order[position] = cell;
                    int next = position + 1;
                    for (int i = position; i < q.Length; i++)
                        if (q[i] != cell)
                            order[next++] = q[i];
                    UInt128 candidate = ScoreOrder(root, order, effective, out int effectiveCount);
                    if (
                        candidate < baseline
                        && (
                            candidate < best
                            || (
                                candidate == best
                                && (
                                    parent.Hits[effective[0]] > parent.Hits[bestEffective[0]]
                                    || (
                                        parent.Hits[effective[0]] == parent.Hits[bestEffective[0]]
                                        && LexEarlier(
                                            effective[..effectiveCount],
                                            bestEffective[..bestCount]
                                        )
                                    )
                                )
                            )
                        )
                    )
                    {
                        best = candidate;
                        effective[..effectiveCount].CopyTo(bestEffective);
                        bestCount = effectiveCount;
                        bestOrder = order.ToArray();
                    }
                    if (q[position] == cell)
                        break;
                }
            return bestOrder;
        }

        private UInt128 ScoreOrder(
            PublicState root,
            ReadOnlySpan<int> order,
            Span<int> effective,
            out int effectiveCount
        )
        {
            UInt128 cost = 0;
            effectiveCount = 0;
            PublicState state = root;
            foreach (int cell in order)
            {
                ExactAnalysis analysis = Analyze(state);
                if (analysis.Hits[cell] == 0)
                    continue;
                effective[effectiveCount++] = cell;
                UInt128 misses = checked(analysis.Total - analysis.Hits[cell]);
                cost = checked(cost + misses);
                foreach (CandidateMass candidate in analysis.Candidates)
                    if ((candidate.Placement.Mask & (1UL << cell)) != 0)
                        cost = checked(
                            cost + LastCost(state.Observe(cell, candidate.Placement).RecoverAll())
                        );
                if (misses == 0)
                    return cost;
                state = state.Observe(cell, null);
            }
            return ThrowHelper.ThrowIfInvalidOperation<UInt128>(
                "First-discovery order must guarantee a discovery."
            );
        }

        private UInt128 LastCost(PublicState state)
        {
            token.ThrowIfCancellationRequested();
            if (!lastCosts.TryGetValue(state, out UInt128 value))
            {
                ExactAnalysis analysis = Analyze(state);
                int cell = P01(state, analysis);
                value = checked(analysis.Total - analysis.Hits[cell]);
                if (value > 0)
                    value = checked(value + LastCost(state.Observe(cell, null)));
                lastCosts.Add(state, value);
            }
            return value;
        }

        private static bool LexEarlier(ReadOnlySpan<int> left, ReadOnlySpan<int> right)
        {
            for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
                if (left[i] != right[i])
                    return left[i] < right[i];
            return left.Length < right.Length;
        }
    }
}
