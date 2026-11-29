using System.Buffers;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

internal sealed class CudaMixedGraph
{
    internal PublicState State { get; }
    internal ExactAnalysis Parent { get; }
    internal int MemoNodes { get; }
    internal int[] Offsets { get; }
    internal int[] To { get; }
    internal int[] Placement { get; }
    internal int[] From { get; }
    internal ulong[] Completions { get; }
    internal ulong[] Ways { get; }
    internal int[] Layers { get; }
    internal ulong[] Masks { get; }
    internal int[] CandidateIds { get; }
    internal int[] IncomingOffsets { get; }
    internal int[] IncomingEdges { get; }
    internal int[] PlacementOffsets { get; }
    internal int[] PlacementEdges { get; }
    internal int NodeCount => Ways.Length;
    internal long DeviceBytes =>
        checked(
            2L * NodeCount * 45 * 4
            + (long)Masks.Length * 45 * 4
            + (long)To.Length * 36
            + (long)NodeCount * 20
            + 4L * Masks.Length
            + 2_000_000
        );

    internal CudaMixedGraph(
        PublicState state,
        ExactAnalysis parent,
        int memoNodes,
        int[] offsets,
        int[] to,
        int[] placement,
        int[] from,
        ulong[] completions,
        ulong[] ways,
        int[] layers,
        ulong[] masks,
        int[] candidateIds
    )
    {
        (
            State,
            Parent,
            MemoNodes,
            Offsets,
            To,
            Placement,
            From,
            Completions,
            Ways,
            Layers,
            Masks,
            CandidateIds
        ) = (
            state,
            parent,
            memoNodes,
            offsets,
            to,
            placement,
            from,
            completions,
            ways,
            layers,
            masks,
            candidateIds
        );
        IncomingOffsets = new int[NodeCount + 1];
        PlacementOffsets = new int[masks.Length + 1];
        for (int e = 0; e < to.Length; e++)
        {
            if (to[e] >= 0)
                IncomingOffsets[to[e] + 1]++;
            if (placement[e] >= 0)
                PlacementOffsets[placement[e] + 1]++;
        }
        for (int i = 1; i < IncomingOffsets.Length; i++)
            IncomingOffsets[i] += IncomingOffsets[i - 1];
        for (int i = 1; i < PlacementOffsets.Length; i++)
            PlacementOffsets[i] += PlacementOffsets[i - 1];
        IncomingEdges = new int[IncomingOffsets[^1]];
        PlacementEdges = new int[PlacementOffsets[^1]];
        int[]? rented = null;
        Span<int> incoming =
            IncomingOffsets.Length <= Cells.StackallocThreshold
                ? stackalloc int[IncomingOffsets.Length]
                : (rented = ArrayPool<int>.Shared.Rent(IncomingOffsets.Length)).AsSpan(
                    0,
                    IncomingOffsets.Length
                );
        Span<int> placements = stackalloc int[PlacementOffsets.Length];
        try
        {
            IncomingOffsets.CopyTo(incoming);
            PlacementOffsets.CopyTo(placements);
            // Global edge order is CPU parent-node order followed by its outgoing edge order.
            for (int e = 0; e < to.Length; e++)
            {
                if (to[e] >= 0)
                    IncomingEdges[incoming[to[e]]++] = e;
                if (placement[e] >= 0)
                    PlacementEdges[placements[placement[e]]++] = e;
            }
        }
        finally
        {
            if (rented is not null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }
}
