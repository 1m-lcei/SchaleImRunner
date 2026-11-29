using System.Numerics;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Inference;

internal delegate T SupportSelection<T>(ulong eligible, ReadOnlySpan<ulong> candidates);

/// <summary>Feasibility witnesses only; no posterior counts or child observations.</summary>
internal static class SupportKernel
{
    internal static TResult Select<TStrategy, TResult>(
        PublicState state,
        WorkerArena arena,
        SupportSelection<TResult> select,
        CancellationToken token = default
    )
        where TStrategy : struct
    {
        if (typeof(TStrategy) != typeof(G07Strategy) && typeof(TStrategy) != typeof(C06Strategy))
            ThrowHelper.ThrowIfInvalidOperation("Unsupported support strategy type.");
        ArgumentOutOfRangeException.ThrowIfLessThan(state.RemainingCount, 2, nameof(state));
        bool retry = arena.RetainedBytes != 0;
        while (true)
        {
            try
            {
                return Once<TStrategy, TResult>(state, arena, select, token);
            }
            catch (ObservationResourceLimitException) when (retry)
            {
                retry = false;
                arena.PrepareColdRetry();
            }
        }
    }

    private static TResult Once<TStrategy, TResult>(
        PublicState state,
        WorkerArena arena,
        SupportSelection<TResult> select,
        CancellationToken token
    )
        where TStrategy : struct
    {
        arena.Begin();
        try
        {
            token.ThrowIfCancellationRequested();
            var geometry = arena.Geometry(state.Preset);
            int capacity =
                typeof(TStrategy) == typeof(C06Strategy) ? geometry.Placements.Length : 0;
            arena.Reserve(checked(256L + capacity * 8L));
            Span<ulong> candidates =
                capacity <= Cells.StackallocThreshold
                    ? stackalloc ulong[capacity]
                    : new ulong[capacity];
            var search = new Search(state, arena, geometry, token);
            int count = 0;
            ulong support = 0;
            int counts = state.Remaining[0] | state.Remaining[1] << 6 | state.Remaining[2] << 12;
            for (int id = 0; id < geometry.Placements.Length; id++)
            {
                token.ThrowIfCancellationRequested();
                var placement = geometry.Placements[id];
                if (
                    state.Remaining[placement.Kind] == 0
                    || (placement.Mask & ~state.Unknown) != 0
                    || (
                        typeof(TStrategy) != typeof(C06Strategy) && (placement.Mask & ~support) == 0
                    )
                )
                    continue;
                var forced = new ObservationNode(
                    geometry.ScanMasks[id],
                    counts - (1 << (placement.Kind * 6)),
                    0
                );
                if (!search.Find(forced, out ulong witness))
                    continue;
                support |= placement.Mask | witness;
                if (typeof(TStrategy) == typeof(C06Strategy))
                    candidates[count++] = placement.Mask;
            }
            if (support == 0)
                throw new InconsistentPublicStateException();
            // Dominance removes cells only for one remaining item; with two or more G equals W.
            return select(support, candidates[..count]);
        }
        finally
        {
            arena.Reset();
        }
    }

    private sealed class Search(
        PublicState state,
        WorkerArena arena,
        GeometryCatalog geometry,
        CancellationToken token
    )
    {
        private readonly ulong available = GeometryCatalog.ToScan(state.Unknown);

        internal bool Find(ObservationNode node, out ulong witness)
        {
            token.ThrowIfCancellationRequested();
            witness = 0;
            if (node.Counts == 0)
                return true;
            int position = node.Position;
            while (
                position < Cells.Count && ((available & ~node.Occupied) & (1UL << position)) == 0
            )
                position++;
            if (position == Cells.Count)
                return false;
            node = node with
            {
                Position = (byte)position,
                Occupied = node.Occupied & (Cells.All << position),
            };
            if (arena.Memo.TryGetValue(node, out var cached))
            {
                witness = (ulong)cached.Count;
                return witness != 0;
            }
            int area = 0;
            for (int kind = 0; kind < 3; kind++)
                area +=
                    node.Get(kind)
                    * state.Preset.Kinds[kind].Height
                    * state.Preset.Kinds[kind].Width;
            int free = BitOperations.PopCount(available & (Cells.All << position) & ~node.Occupied);
            if (area <= free)
            {
                foreach (int id in geometry.AtAnchor(position))
                {
                    var placement = geometry.Placements[id];
                    ulong mask = geometry.ScanMasks[id];
                    if (
                        node.Get(placement.Kind) == 0
                        || (placement.Mask & ~state.Unknown) != 0
                        || (mask & node.Occupied) != 0
                    )
                        continue;
                    var next = new ObservationNode(
                        node.Occupied | mask,
                        node.Counts - (1 << (placement.Kind * 6)),
                        (byte)(position + 1)
                    );
                    if (!Find(next, out ulong suffix))
                        continue;
                    witness = placement.Mask | suffix;
                    break;
                }
                if (witness == 0 && area < free)
                    Find(node with { Position = (byte)(position + 1) }, out witness);
            }
            arena.Add(node, witness);
            return witness != 0;
        }
    }
}
