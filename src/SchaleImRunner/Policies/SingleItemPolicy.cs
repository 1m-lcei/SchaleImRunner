using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

internal static class SingleItemPolicy
{
    internal static int Select(PublicState state, CancellationToken token = default)
    {
        Span<ulong> masks = stackalloc ulong[2 * Cells.Count];
        int count = Enumerate(state, masks, token);
        return Select(masks[..count], state.IsInitial, token);
    }

    internal static UInt128 Cost(PublicState state, CancellationToken token = default)
    {
        Span<ulong> masks = stackalloc ulong[2 * Cells.Count];
        int count = Enumerate(state, masks, token);
        int cost = 0;
        bool initial = state.IsInitial;
        while (count != 0)
        {
            int cell = Select(masks[..count], initial, token);
            count = Miss(masks[..count], cell);
            cost += count;
            initial = false;
        }
        return (UInt128)cost;
    }

    // Continuation scores coordinate-first greedy play, without P01 replanning or symmetry shortcuts.
    internal static UInt128 OriginalCost(PublicState state, CancellationToken token = default)
    {
        Span<ulong> masks = stackalloc ulong[2 * Cells.Count];
        int count = Enumerate(state, masks, token);
        Span<int> hits = stackalloc int[Cells.Count];
        int cost = 0;
        while (count != 0)
        {
            token.ThrowIfCancellationRequested();
            CountHits(masks[..count], hits);
            count = Miss(masks[..count], Greedy(hits));
            cost += count;
        }
        return (UInt128)cost;
    }

    private static int Enumerate(PublicState state, Span<ulong> masks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(state);
        if (state.RemainingCount != 1 || state.KnownUnopened != 0 || state.IsComplete)
            ThrowHelper.ThrowIfInvalidOperation(
                "Single-item search requires one remaining item and no pending recovery."
            );
        int kind = 0;
        while (state.Remaining[kind] == 0)
            kind++;
        ItemKind item = state.Preset.Kinds[kind];
        int count = Add(item.Height, item.Width, state.Unknown, masks);
        if (item.Height != item.Width)
            count += Add(item.Width, item.Height, state.Unknown, masks[count..]);
        if (count == 0)
            ThrowHelper.ThrowIfInvalidOperation("Single-item state has no legal placement.");
        return count;
    }

    private static int Add(int height, int width, ulong unknown, Span<ulong> masks)
    {
        int count = 0;
        for (int row = 0; row <= Cells.Rows - height; row++)
        for (int column = 0; column <= Cells.Columns - width; column++)
        {
            ulong mask = Cells.Rectangle(row, column, height, width);
            if ((mask & unknown) == mask)
                masks[count++] = mask;
        }
        return count;
    }

    private static int Select(ReadOnlySpan<ulong> masks, bool initial, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Span<int> hits = stackalloc int[Cells.Count];
        CountHits(masks, hits);
        int first = Greedy(hits);
        ulong tied = 0;
        for (int cell = first; cell < Cells.Count; cell++)
            if (hits[cell] == hits[first])
                tied |= 1UL << cell;
        if (initial || hits[first] == masks.Length || OneOrbit(masks, tied, token))
            return first;
        int best = first,
            bestCost = int.MaxValue;
        Span<ulong> future = stackalloc ulong[2 * Cells.Count];
        Span<int> futureHits = stackalloc int[Cells.Count];
        for (int cell = first; cell < Cells.Count; cell++)
        {
            if (hits[cell] != hits[first])
                continue;
            masks.CopyTo(future);
            int count = Miss(future[..masks.Length], cell);
            int cost = count;
            // P01 scores the original greedy continuation, not further P01 replanning.
            while (count != 0)
            {
                token.ThrowIfCancellationRequested();
                CountHits(future[..count], futureHits);
                count = Miss(future[..count], Greedy(futureHits));
                cost += count;
            }
            if (cost < bestCost)
            {
                best = cell;
                bestCost = cost;
            }
        }
        return best;
    }

    // Symmetry is a policy short-circuit: coordinate-first greedy futures can have unequal costs.
    private static bool OneOrbit(ReadOnlySpan<ulong> masks, ulong tied, CancellationToken token)
    {
        if ((tied & (tied - 1)) == 0)
            return true;
        ulong support = 0;
        foreach (ulong mask in masks)
            support |= mask;
        Span<ulong> regions = stackalloc ulong[Cells.Count + 1];
        int regionCount = 1;
        regions[0] = support;
        ulong remaining = support;
        while (remaining != 0)
        {
            ulong component = 1UL << Cells.First(remaining),
                previous;
            do
            {
                previous = component;
                foreach (ulong mask in masks)
                    if ((component & mask) != 0)
                        component |= mask;
            } while (previous != component);
            if (component != support)
                regions[regionCount++] = component;
            remaining &= ~component;
        }
        Span<ulong> sorted = stackalloc ulong[2 * Cells.Count];
        masks.CopyTo(sorted);
        sorted = sorted[..masks.Length];
        sorted.Sort();
        Span<Symmetry> generators = stackalloc Symmetry[7 * (Cells.Count + 1)];
        int generatorCount = 0;
        foreach (ulong region in regions[..regionCount])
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
            for (int transform = 1; transform < (height == width ? 8 : 4); transform++)
            {
                token.ThrowIfCancellationRequested();
                var map = new Symmetry(top, left, height, width, transform);
                bool preserves = true;
                foreach (ulong mask in masks)
                    if (sorted.BinarySearch(map.Map(mask)) < 0)
                    {
                        preserves = false;
                        break;
                    }
                // Preserving all placements also preserves their strict-dominance eligible set G.
                if (preserves)
                    generators[generatorCount++] = map;
            }
        }
        ulong orbit = 1UL << Cells.First(tied),
            old;
        do
        {
            token.ThrowIfCancellationRequested();
            old = orbit;
            foreach (Symmetry map in generators[..generatorCount])
                orbit |= map.Map(orbit);
        } while (old != orbit);
        return (tied & ~orbit) == 0;
    }

    private readonly record struct Symmetry(int Top, int Left, int Height, int Width, int Transform)
    {
        internal ulong Map(ulong mask)
        {
            ulong rectangle = Cells.Rectangle(Top, Left, Height, Width);
            ulong result = mask & ~rectangle;
            foreach (int cell in Cells.Indices(mask & rectangle))
            {
                int r = cell / Cells.Columns - Top,
                    c = cell % Cells.Columns - Left;
                (r, c) = Transform switch
                {
                    1 => (Height - 1 - r, c),
                    2 => (r, Width - 1 - c),
                    3 => (Height - 1 - r, Width - 1 - c),
                    4 => (c, r),
                    5 => (Width - 1 - c, r),
                    6 => (c, Height - 1 - r),
                    _ => (Width - 1 - c, Height - 1 - r),
                };
                result |= 1UL << ((Top + r) * Cells.Columns + Left + c);
            }
            return result;
        }
    }

    private static void CountHits(ReadOnlySpan<ulong> masks, Span<int> hits)
    {
        hits.Clear();
        foreach (ulong mask in masks)
        foreach (int cell in Cells.Indices(mask))
            hits[cell]++;
    }

    private static int Greedy(ReadOnlySpan<int> hits)
    {
        int best = 0;
        for (int cell = 1; cell < hits.Length; cell++)
            if (hits[cell] > hits[best])
                best = cell;
        return best;
    }

    private static int Miss(Span<ulong> masks, int cell)
    {
        int count = 0;
        ulong bit = 1UL << cell;
        foreach (ulong mask in masks)
            if ((mask & bit) == 0)
                masks[count++] = mask;
        return count;
    }
}
