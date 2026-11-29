using System.Numerics;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public sealed partial class ReferencePolicyEvaluator
{
    // Includes the bounded visited set's old/new tables during growth, constraints and search stack.
    internal const long CoverWorkspaceBytes = 16L << 20;

    internal static ulong GridFor(Preset preset)
    {
        bool grid8 = true,
            grid15 = true;
        foreach (ItemKind kind in preset.Kinds)
        {
            grid8 &= kind.Height >= 2 && kind.Width >= 2;
            grid15 &= kind.Height + kind.Width - 1 >= 3;
            if (kind.Count > 0 && kind.Height * kind.Width < 2)
                ThrowHelper.ThrowIfInvalidOperation("G07 requires items of area at least two.");
        }
        ulong grid = 0;
        for (int cell = 0; cell < Cells.Count; cell++)
        {
            int row = cell / Cells.Columns,
                column = cell % Cells.Columns;
            if (
                grid8 ? row % 2 == 1 && column % 2 == 1
                : grid15 ? (column - row + 6) % 3 == 1
                : (row + column) % 2 == 1
            )
                grid |= 1UL << cell;
        }
        return grid;
    }

    internal static int SelectGrid(Preset preset, ulong support) =>
        Cells.First(GridFor(preset) & support);

    internal static int SelectGrid(Preset preset, ExactAnalysis analysis) =>
        SelectGrid(preset, analysis, SelectGrid(preset, analysis.W));

    internal static int SelectGrid(Preset preset, ExactAnalysis analysis, int first)
    {
        if ((analysis.G & (1UL << first)) != 0)
            return first;
        foreach (int other in Cells.Indices(analysis.G))
        {
            bool extra = false,
                missing = false;
            foreach (CandidateMass candidate in analysis.Candidates)
            {
                bool a = (candidate.Placement.Mask & (1UL << first)) != 0;
                bool b = (candidate.Placement.Mask & (1UL << other)) != 0;
                missing |= a && !b;
                extra |= b && !a;
            }
            if (!missing && extra)
                return other;
        }
        return ThrowHelper.ThrowIfInvalidOperation<int>("No dominating eligible grid replacement.");
    }

    internal static int SelectCover(ExactAnalysis analysis, CancellationToken token)
    {
        Span<ulong> placements =
            analysis.Candidates.Length <= Cells.StackallocThreshold
                ? stackalloc ulong[analysis.Candidates.Length]
                : new ulong[analysis.Candidates.Length];
        for (int i = 0; i < placements.Length; i++)
            placements[i] = analysis.Candidates[i].Placement.Mask;
        return SelectCover(analysis.G, placements, token);
    }

    internal static int SelectCover(
        ulong eligible,
        ReadOnlySpan<ulong> placements,
        CancellationToken token
    )
    {
        ulong cover = MinimumCover(eligible, placements, token);
        int selected = -1,
            most = -1;
        while (cover != 0)
        {
            ulong bit = cover & (0UL - cover);
            cover &= cover - 1;
            int hits = 0;
            foreach (ulong mask in placements)
                if ((mask & bit) != 0)
                    hits++;
            if (hits > most)
            {
                selected = BitOperations.TrailingZeroCount(bit);
                most = hits;
            }
        }
        return selected;
    }

    internal static ulong MinimumCover(
        ulong eligible,
        ReadOnlySpan<ulong> placements,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        var unique = new HashSet<ulong>();
        foreach (ulong placement in placements)
        {
            token.ThrowIfCancellationRequested();
            ulong mask = placement & eligible;
            if (mask == 0)
                ThrowHelper.ThrowIfInvalidOperation("Candidate cannot be covered.");
            unique.Add(mask);
        }
        ulong[] ordered = new ulong[unique.Count];
        unique.CopyTo(ordered);
        Array.Sort(
            ordered,
            (a, b) =>
            {
                int size = BitOperations.PopCount(a).CompareTo(BitOperations.PopCount(b));
                return size != 0 ? size : a.CompareTo(b);
            }
        );
        // Supersets impose no extra constraint, but still count in the final choice.
        int count = 0;
        foreach (ulong mask in ordered)
        {
            token.ThrowIfCancellationRequested();
            bool redundant = false;
            for (int i = 0; i < count; i++)
                if ((ordered[i] & mask) == ordered[i])
                {
                    redundant = true;
                    break;
                }
            if (!redundant)
                ordered[count++] = mask;
        }
        ReadOnlySpan<ulong> constraints = ordered.AsSpan(0, count);
        ulong best = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ulong options = 0;
            foreach (ulong mask in constraints)
                if ((mask & best) == 0)
                    options |= mask;
            if (options == 0)
                break;
            ulong next = 0;
            int maximum = -1;
            while (options != 0)
            {
                ulong bit = options & (0UL - options);
                options &= options - 1;
                int hits = 0;
                foreach (ulong mask in constraints)
                    if ((mask & best) == 0 && (mask & bit) != 0)
                        hits++;
                if (hits > maximum)
                {
                    maximum = hits;
                    next = bit;
                }
            }
            best |= next;
        }
        int bestSize = BitOperations.PopCount(best);
        var visited = new HashSet<ulong>();
        Search(0, 0, constraints);
        return best;

        void Search(ulong chosen, int size, ReadOnlySpan<ulong> uncovered)
        {
            token.ThrowIfCancellationRequested();
            // Eviction only repeats work; it never removes a possible solution.
            if (visited.Count >= 200_000)
                visited.Clear();
            if (!visited.Add(chosen))
                return;
            if (uncovered.IsEmpty)
            {
                ulong difference = chosen ^ best;
                if (
                    size < bestSize
                    || (
                        size == bestSize
                        && difference != 0
                        && (chosen & (difference & (0UL - difference))) != 0
                    )
                )
                {
                    best = chosen;
                    bestSize = size;
                }
                return;
            }
            int lowerBound = 0;
            ulong disjoint = 0;
            foreach (ulong mask in uncovered)
                if ((mask & disjoint) == 0)
                {
                    disjoint |= mask;
                    lowerBound++;
                }
            // Equality remains searchable for lexicographically earlier covers.
            if (size + lowerBound > bestSize)
                return;
            Span<ulong> next =
                uncovered.Length <= Cells.StackallocThreshold
                    ? stackalloc ulong[uncovered.Length]
                    : new ulong[uncovered.Length];
            ulong pivot = uncovered[0];
            while (pivot != 0)
            {
                ulong bit = pivot & (0UL - pivot);
                pivot &= pivot - 1;
                int nextCount = 0;
                foreach (ulong mask in uncovered)
                    if ((mask & bit) == 0)
                        next[nextCount++] = mask;
                Search(chosen | bit, size + 1, next[..nextCount]);
            }
        }
    }

    internal static bool OneOrbit(
        ExactAnalysis analysis,
        ReadOnlySpan<int> tied,
        CancellationToken token
    )
    {
        var masses = new Dictionary<Placement, UInt128>(analysis.Candidates.Length);
        ulong support = 0;
        foreach (CandidateMass candidate in analysis.Candidates)
        {
            masses.Add(candidate.Placement, candidate.Mass);
            support |= candidate.Placement.Mask;
        }
        List<ulong> regions = [support];
        ulong remaining = support;
        while (remaining != 0)
        {
            ulong component = 1UL << Cells.First(remaining),
                previous;
            do
            {
                previous = component;
                foreach (CandidateMass candidate in analysis.Candidates)
                    if ((component & candidate.Placement.Mask) != 0)
                        component |= candidate.Placement.Mask;
            } while (previous != component);
            if (component != support)
                regions.Add(component);
            remaining &= ~component;
        }
        List<Func<ulong, ulong>> generators = [];
        foreach (ulong region in regions)
        {
            int top = Cells.Rows,
                left = Cells.Columns,
                bottom = 0,
                right = 0;
            foreach (int cell in Cells.Indices(region))
            {
                top = Math.Min(top, cell / Cells.Columns);
                left = Math.Min(left, cell % Cells.Columns);
                bottom = Math.Max(bottom, cell / Cells.Columns);
                right = Math.Max(right, cell % Cells.Columns);
            }
            int height = bottom - top + 1,
                width = right - left + 1;
            ulong rectangle = Cells.Rectangle(top, left, height, width);
            for (int transform = 1; transform < (height == width ? 8 : 4); transform++)
            {
                token.ThrowIfCancellationRequested();
                int t = transform;
                ulong Map(ulong mask)
                {
                    ulong result = mask & ~rectangle;
                    foreach (int cell in Cells.Indices(mask & rectangle))
                    {
                        int r = cell / Cells.Columns - top,
                            c = cell % Cells.Columns - left;
                        (r, c) = t switch
                        {
                            1 => (height - 1 - r, c),
                            2 => (r, width - 1 - c),
                            3 => (height - 1 - r, width - 1 - c),
                            4 => (c, r),
                            5 => (width - 1 - c, r),
                            6 => (c, height - 1 - r),
                            _ => (width - 1 - c, height - 1 - r),
                        };
                        result |= 1UL << ((top + r) * Cells.Columns + left + c);
                    }
                    return result;
                }
                bool preserves = Map(analysis.G) == analysis.G;
                if (preserves)
                    foreach (CandidateMass candidate in analysis.Candidates)
                        if (
                            !masses.TryGetValue(
                                new(candidate.Placement.Kind, Map(candidate.Placement.Mask)),
                                out UInt128 mass
                            )
                            || mass != candidate.Mass
                        )
                        {
                            preserves = false;
                            break;
                        }
                if (preserves)
                    generators.Add(Map);
            }
        }
        ulong orbit = 1UL << tied[0],
            old;
        do
        {
            old = orbit;
            foreach (var map in generators)
                orbit |= map(orbit);
        } while (old != orbit);
        foreach (int cell in tied)
            if ((orbit & (1UL << cell)) == 0)
                return false;
        return true;
    }
}
