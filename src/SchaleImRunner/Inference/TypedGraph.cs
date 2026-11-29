using System.Numerics;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

public readonly record struct TypedEdge(int To, int PlacementId);

public readonly record struct TypedNode(int EdgeStart, int EdgeCount);

/// <summary>Positive suffix paths only; merged states retain every typed incoming edge.</summary>
public sealed class TypedGraph
{
    private readonly TypedNode[] nodes;
    private readonly TypedEdge[] edges;
    private readonly ulong[]? narrowSuffix;
    private readonly UInt128[]? wideSuffix;
    public bool UsesUInt64 => narrowSuffix is not null;

    public UInt128 Suffix(int node) =>
        narrowSuffix is not null ? narrowSuffix[node] : wideSuffix![node];

    public ReadOnlySpan<TypedNode> Nodes => nodes;
    public ReadOnlySpan<TypedEdge> Edges => edges;
    public int Root { get; }
    public UInt128 Total => Root < 0 ? 0 : Suffix(Root);
    public long PeakEstimatedBytes { get; }
    internal const long BuildFixedBytes = 64L << 20;

    internal TypedGraph(
        GeometryCatalog geometry,
        ulong available,
        int? maxStates,
        int? maxEdges,
        long? maxBytes,
        CancellationToken cancellationToken
    )
    {
        var builder = new Builder(geometry, maxStates, maxEdges, maxBytes, cancellationToken);
        var kinds = geometry.Preset.Kinds;
        Root = builder.Visit(
            0,
            GeometryCatalog.ToScan(Cells.All ^ available),
            kinds[0].Count | (kinds[1].Count << 6) | (kinds[2].Count << 12)
        );
        if (Root < 0 || builder.Suffix[Root] <= ulong.MaxValue)
        {
            narrowSuffix = new ulong[builder.Suffix.Count];
            for (int i = 0; i < narrowSuffix.Length; i++)
                narrowSuffix[i] = checked((ulong)builder.Suffix[i]);
        }
        else
            wideSuffix = builder.Suffix.ToArray();
        nodes = builder.Nodes.ToArray();
        edges = builder.Edges.ToArray();
        PeakEstimatedBytes = builder.EstimatedBytes;
        cancellationToken.ThrowIfCancellationRequested();
    }

    private readonly record struct State(ulong Occupied, int Counts, byte Position);

    internal sealed class Builder(
        GeometryCatalog geometry,
        int? maxStates,
        int? maxEdges,
        long? maxBytes,
        CancellationToken cancellationToken
    )
    {
        internal readonly List<TypedNode> Nodes = [new(0, 0)];
        internal readonly List<byte> Positions = [Cells.Count];
        internal readonly List<UInt128> Suffix = [1];
        internal readonly List<TypedEdge> Edges = [];
        private readonly Dictionary<State, int> memo = [];
        private int visited;
        internal long EstimatedBytes { get; private set; } = BuildFixedBytes;

        private void Preflight(int states, int edges)
        {
            // Includes doubled List/Dictionary capacities, old growth buffers, and frozen copies.
            long estimate = checked(BuildFixedBytes + (long)states * 256 + (long)edges * 32);
            if (maxBytes.HasValue && estimate > maxBytes.Value)
                throw new SamplerLimitException("Sampler estimated-byte budget exceeded.");
            EstimatedBytes = estimate;
        }

        internal int Visit(int position, ulong occupied, int counts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (counts == 0)
                return 0;
            while ((occupied & 1) != 0 && position < Cells.Count)
            {
                occupied >>= 1;
                position++;
            }
            if (position == Cells.Count)
                return -1;
            int area = 0;
            for (int kind = 0; kind < 3; kind++)
            {
                var shape = geometry.Preset.Kinds[kind];
                area += ((counts >> (kind * 6)) & 63) * shape.Height * shape.Width;
            }
            if (area > Cells.Count - position - BitOperations.PopCount(occupied))
                return -1;
            var state = new State(occupied, counts, (byte)position);
            if (memo.TryGetValue(state, out int known))
                return known;
            visited = checked(visited + 1);
            if (maxStates.HasValue && visited > maxStates.Value)
                throw new SamplerLimitException("Sampler expanded-state budget exceeded.");
            Preflight(visited, Edges.Count);
            // Three rectangle kinds have at most two orientations at their scan anchor.
            Span<TypedEdge> outgoing = stackalloc TypedEdge[7];
            int length = 0;
            int skip = Visit(position + 1, occupied >> 1, counts);
            if (skip >= 0)
                outgoing[length++] = new(skip, -1);
            foreach (int id in geometry.AtAnchor(position))
            {
                var placement = geometry.Placements[id];
                int shift = placement.Kind * 6;
                if (((counts >> shift) & 63) == 0)
                    continue;
                ulong mask = geometry.ScanMasks[id] >> position;
                if ((mask & occupied) != 0)
                    continue;
                int child = Visit(position + 1, (occupied | mask) >> 1, counts - (1 << shift));
                if (child >= 0)
                    outgoing[length++] = new(child, id);
            }
            int result = -1;
            if (length > 0)
            {
                if (maxEdges.HasValue && Edges.Count > maxEdges.Value - length)
                    throw new SamplerLimitException("Sampler edge budget exceeded.");
                Preflight(visited, checked(Edges.Count + length));
                UInt128 total = 0;
                int start = Edges.Count;
                foreach (var edge in outgoing[..length])
                {
                    total = checked(total + Suffix[edge.To]);
                    Edges.Add(edge);
                }
                result = Nodes.Count;
                Nodes.Add(new(start, length));
                Positions.Add((byte)position);
                Suffix.Add(total);
            }
            memo.Add(state, result);
            return result;
        }
    }
}
