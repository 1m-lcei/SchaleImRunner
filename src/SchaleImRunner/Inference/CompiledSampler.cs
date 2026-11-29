using System.Buffers.Binary;
using System.Security.Cryptography;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

public sealed class SamplerLimitException : Exception
{
    internal SamplerLimitException(string message)
        : base(message) { }
}

public sealed class CompiledSampler
{
    public static ReadOnlySpan<byte> Version => "typed-frontier-column-rank/v1"u8;
    public Preset Preset { get; }
    public ulong Available { get; }
    public GeometryCatalog Geometry { get; }
    public TypedGraph Graph { get; }
    public UInt128 Total => Graph.Total;
    public int NodeCount => Graph.Nodes.Length;
    public int EdgeCount => Graph.Edges.Length;

    /// <summary>Graph arrays only; excludes geometry, builder, and object overhead.</summary>
    public long GraphPayloadBytes =>
        checked((long)NodeCount * (Graph.UsesUInt64 ? 16 : 24) + (long)EdgeCount * 8);

    /// <summary>Conservative owned immutable allocation estimate, including geometry and headers.</summary>
    public long RetainedBytes => checked((64L << 10) + GraphPayloadBytes);
    public long EstimatedBytes => RetainedBytes;

    /// <summary>Build allocation envelope including growth buffers and frozen copies; not process peak.</summary>
    public long PeakEstimatedBytes => Graph.PeakEstimatedBytes;

    /// <summary>Optional diagnostic limits bound expanded memo misses, edges, and estimated build bytes.</summary>
    public CompiledSampler(
        Preset preset,
        ulong available = Cells.All,
        int? maxStates = null,
        int? maxEdges = null,
        long? maxBytes = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(preset);
        Cells.Validate(available);
        ThrowHelper.ThrowIfNegativeOrZero(maxStates);
        ThrowHelper.ThrowIfNegativeOrZero(maxEdges);
        ThrowHelper.ThrowIfNegativeOrZero(maxBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (maxBytes.HasValue && maxBytes.Value < TypedGraph.BuildFixedBytes)
            throw new SamplerLimitException("Sampler estimated-byte budget exceeded.");
        Preset = preset;
        Available = available;
        Geometry = GeometryCatalog.Shared(preset);
        Graph = new(Geometry, available, maxStates, maxEdges, maxBytes, cancellationToken);
    }

    /// <summary>Draws a newly owned typed board uniformly from the legal boards.</summary>
    public Placement[] Sample() => Sample(RandomNumberGenerator.Fill);

    internal Placement[] Sample(Action<Span<byte>> fill)
    {
        UInt128 total = Total;
        if (total == 0)
            throw new InvalidOperationException("The sampler domain has no boards.");
        if (total == 1)
            return Unrank(0);

        UInt128 mask = UInt128.MaxValue >> (int)UInt128.LeadingZeroCount(total - 1);
        Span<byte> bytes = stackalloc byte[16];
        UInt128 rank;
        do
        {
            fill(bytes);
            rank = BinaryPrimitives.ReadUInt128LittleEndian(bytes) & mask;
        } while (rank >= total);
        return Unrank(rank);
    }

    /// <summary>Returns a newly owned, kind/mask sorted typed board.</summary>
    public Placement[] Unrank(UInt128 rank)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rank, Total);
        int count = 0;
        foreach (var kind in Preset.Kinds)
            count += kind.Count;
        var board = new Placement[count];
        int length = 0;
        int nodeId = Graph.Root;
        while (Graph.Nodes[nodeId].EdgeCount != 0)
        {
            var node = Graph.Nodes[nodeId];
            foreach (var edge in Graph.Edges.Slice(node.EdgeStart, node.EdgeCount))
            {
                UInt128 ways = Graph.Suffix(edge.To);
                if (rank >= ways)
                {
                    rank -= ways;
                    continue;
                }
                if (edge.PlacementId >= 0)
                    board[length++] = Geometry.Placements[edge.PlacementId];
                nodeId = edge.To;
                break;
            }
        }
        Array.Sort(
            board,
            static (left, right) =>
                left.Kind != right.Kind
                    ? left.Kind.CompareTo(right.Kind)
                    : left.Mask.CompareTo(right.Mask)
        );
        return board;
    }

    public UInt128 Rank(ReadOnlySpan<Placement> board)
    {
        Span<int> remaining = stackalloc int[3];
        remaining.Clear();
        ulong occupied = 0;
        foreach (var placement in board)
        {
            Preset.Validate(placement);
            if ((placement.Mask & ~Available) != 0 || (placement.Mask & occupied) != 0)
                throw new ArgumentException(
                    "Board placements overlap or leave the available cells.",
                    nameof(board)
                );
            occupied |= placement.Mask;
            remaining[placement.Kind]++;
        }
        for (int kind = 0; kind < 3; kind++)
            if (remaining[kind] != Preset.Kinds[kind].Count)
                throw new ArgumentException("Board has incorrect kind counts.", nameof(board));
        if (Total == 0)
            throw new ArgumentException("The sampler domain has no boards.", nameof(board));
        UInt128 rank = 0;
        int nodeId = Graph.Root;
        while (Graph.Nodes[nodeId].EdgeCount != 0)
        {
            var node = Graph.Nodes[nodeId];
            int selected = -1;
            foreach (var edge in Graph.Edges.Slice(node.EdgeStart, node.EdgeCount))
            {
                if (edge.PlacementId < 0)
                    continue;
                var placement = Geometry.Placements[edge.PlacementId];
                foreach (var item in board)
                    if (item == placement)
                        selected = edge.PlacementId;
            }
            bool found = false;
            foreach (var edge in Graph.Edges.Slice(node.EdgeStart, node.EdgeCount))
            {
                if (edge.PlacementId == selected)
                {
                    nodeId = edge.To;
                    found = true;
                    break;
                }
                rank = checked(rank + Graph.Suffix(edge.To));
            }
            if (!found)
                throw new ArgumentException("Board is outside the sampler domain.", nameof(board));
        }
        return rank;
    }
}
