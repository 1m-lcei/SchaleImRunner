using System.Numerics;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

/// <summary>Exact parent posterior, with direct enumeration for at most two remaining items.</summary>
public static class ExactKernel
{
    public static ExactAnalysis Analyze(
        PublicState state,
        WorkerArena arena,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(arena);
        if (state.RemainingCount >= 3)
            return ObservationKernel.AnalyzeParent(state, arena, cancellationToken);
        bool mayRetry = arena.RetainedBytes != 0;
        while (true)
        {
            try
            {
                return AnalyzeSmallOnce(state, arena, cancellationToken);
            }
            catch (ObservationResourceLimitException) when (mayRetry)
            {
                mayRetry = false;
                arena.PrepareColdRetry();
            }
        }
    }

    private static ExactAnalysis AnalyzeSmallOnce(
        PublicState state,
        WorkerArena arena,
        CancellationToken cancellationToken
    )
    {
        arena.Begin();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.RemainingCount == 0)
            {
                arena.Reserve(45 * 16 + 128);
                return new(1, [], new UInt128[Cells.Count], 0, 0);
            }
            var geometry = arena.Geometry(state.Preset);
            arena.Reserve(checked(256L + (long)geometry.Placements.Length * 48 + Cells.Count * 16));
            Span<Placement> enabled = stackalloc Placement[geometry.Placements.Length];
            int length = 0;
            foreach (var placement in geometry.Placements)
                if (state.Remaining[placement.Kind] != 0 && (placement.Mask & ~state.Unknown) == 0)
                    enabled[length++] = placement;
            enabled = enabled[..length];
            // At most 3 kinds * 2 orientations * 45 anchors give 270 candidates and 36,315 pairs.
            Span<uint> masses = stackalloc uint[length];
            masses.Clear();
            uint total = 0;
            if (state.RemainingCount == 1)
            {
                total = (uint)length;
                masses.Fill(1);
            }
            else
            {
                for (int first = 0; first < length; first++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var a = enabled[first];
                    for (int second = first + 1; second < length; second++)
                    {
                        var b = enabled[second];
                        if (
                            (a.Mask & b.Mask) != 0
                            || (a.Kind == b.Kind && state.Remaining[a.Kind] != 2)
                        )
                            continue;
                        total = checked(total + 1);
                        masses[first] = checked(masses[first] + 1);
                        masses[second] = checked(masses[second] + 1);
                    }
                }
            }
            ExactAnalysis.ValidateTotal(total);
            Span<CandidateMass> candidates = stackalloc CandidateMass[length];
            Span<UInt128> supports = stackalloc UInt128[Cells.Count];
            supports.Clear();
            var hits = new UInt128[Cells.Count];
            int kept = 0;
            ulong w = 0;
            for (int i = 0; i < length; i++)
            {
                if (masses[i] == 0)
                    continue;
                var placement = enabled[i];
                candidates[kept] = new(placement, masses[i]);
                w |= placement.Mask;
                ulong mask = placement.Mask;
                while (mask != 0)
                {
                    int cell = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1;
                    hits[cell] = checked(hits[cell] + masses[i]);
                    // One kind has at most 90 geometric placements on this 45-cell board.
                    if (state.RemainingCount == 1)
                        supports[cell] |= (UInt128)1 << kept;
                }
                kept++;
            }
            ulong g = w;
            if (state.RemainingCount == 1)
            {
                ulong cells = w;
                while (cells != 0)
                {
                    int cell = BitOperations.TrailingZeroCount(cells);
                    cells &= cells - 1;
                    ulong others = w & ~(1UL << cell);
                    while (others != 0)
                    {
                        int other = BitOperations.TrailingZeroCount(others);
                        others &= others - 1;
                        if (
                            supports[cell] != supports[other]
                            && (supports[cell] & ~supports[other]) == 0
                        )
                        {
                            g &= ~(1UL << cell);
                            break;
                        }
                    }
                }
            }
            return new(total, candidates[..kept].ToArray(), hits, w, g);
        }
        finally
        {
            arena.Reset();
        }
    }
}
