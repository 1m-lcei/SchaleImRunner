using System.Numerics;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

internal static class GridRolloutPolicy
{
    internal static int SelectHit(
        Preset preset,
        ExactAnalysis analysis,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        int best = -1;
        foreach (int cell in Cells.Indices(ReferencePolicyEvaluator.GridFor(preset) & analysis.W))
        {
            token.ThrowIfCancellationRequested();
            if (best < 0 || analysis.Hits[cell] > analysis.Hits[best])
                best = cell;
        }
        return best >= 0
            ? best
            : ThrowHelper.ThrowIfInvalidOperation<int>("No supported grid anchor.");
    }

    internal static int Select(
        Preset preset,
        ExactAnalysis analysis,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        // One remaining rectangle has at most 2 * 45 placements, each with unit posterior mass.
        int count = analysis.Candidates.Length;
        if (count is < 1 or > 90 || analysis.Total != (UInt128)count)
            ThrowHelper.ThrowIfInvalidOperation("Grid rollout requires a single-item posterior.");
        Span<UInt128> signatures = stackalloc UInt128[Cells.Count];
        signatures.Clear();
        for (int i = 0; i < count; i++)
        {
            CandidateMass candidate = analysis.Candidates[i];
            if (candidate.Mass != 1)
                ThrowHelper.ThrowIfInvalidOperation("Grid rollout requires unit candidate masses.");
            foreach (int cell in Cells.Indices(candidate.Placement.Mask))
                signatures[cell] |= (UInt128)1 << i;
        }
        UInt128 all = ((UInt128)1 << count) - 1;
        ulong grid = ReferencePolicyEvaluator.GridFor(preset);
        int best = -1,
            bestCost = int.MaxValue;
        foreach (int anchor in Cells.Indices(grid & analysis.W))
        {
            token.ThrowIfCancellationRequested();
            int cell = Resolve(anchor, analysis.G, signatures, all);
            UInt128 remaining = all & ~signatures[cell];
            int cost = Count(remaining);
            // Hits finish the search; sum surviving worlds along the legacy G07 miss chain.
            while (remaining != 0)
            {
                token.ThrowIfCancellationRequested();
                ulong support = 0;
                for (int other = 0; other < Cells.Count; other++)
                    if ((signatures[other] & remaining) != 0)
                        support |= 1UL << other;
                ulong eligible = support;
                foreach (int a in Cells.Indices(support))
                {
                    UInt128 hits = signatures[a] & remaining;
                    foreach (int b in Cells.Indices(support))
                    {
                        UInt128 otherHits = signatures[b] & remaining;
                        if (hits != otherHits && (hits & otherHits) == hits)
                        {
                            eligible &= ~(1UL << a);
                            break;
                        }
                    }
                }
                int next = Resolve(Cells.First(grid & support), eligible, signatures, remaining);
                remaining &= ~signatures[next];
                cost += Count(remaining);
            }
            if (cost < bestCost)
            {
                best = cell;
                bestCost = cost;
            }
        }
        if (best < 0)
            ThrowHelper.ThrowIfInvalidOperation("No supported grid anchor.");
        return best;
    }

    private static int Resolve(
        int anchor,
        ulong eligible,
        ReadOnlySpan<UInt128> signatures,
        UInt128 remaining
    )
    {
        if ((eligible & (1UL << anchor)) != 0)
            return anchor;
        UInt128 hits = signatures[anchor] & remaining;
        foreach (int cell in Cells.Indices(eligible))
        {
            UInt128 other = signatures[cell] & remaining;
            if (hits != other && (hits & other) == hits)
                return cell;
        }
        return ThrowHelper.ThrowIfInvalidOperation<int>("No dominating eligible grid replacement.");
    }

    private static int Count(UInt128 value) =>
        BitOperations.PopCount((ulong)value) + BitOperations.PopCount((ulong)(value >> 64));
}
