using System.Numerics;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

/// <summary>One shared typed frontier build, followed by immutable root-local GPU views.</summary>
public sealed class CudaGraphCatalog
{
    private static readonly CudaRootSpec[] supportedRoots =
    [
        new(7, 2, 1),
        new(6, 3, 1),
        new(7, 3, 1),
        new(5, 4, 1),
        new(6, 4, 1),
        new(7, 1, 2),
        new(6, 2, 2),
        new(7, 2, 2),
        new(5, 3, 2),
        new(6, 3, 2),
        new(7, 3, 2),
        new(4, 4, 2),
        new(5, 4, 2),
        new(6, 4, 2),
    ];
    private readonly CudaGraph[] graphs;
    public static ReadOnlySpan<CudaRootSpec> SupportedRoots => supportedRoots;
    public GeometryCatalog Geometry { get; }
    public ulong Available { get; }
    public ReadOnlySpan<CudaGraph> Graphs => graphs;
    public long RetainedBytes { get; }
    public long PeakEstimatedBytes { get; }
    public int SharedNodeCount { get; }
    public int SharedEdgeCount { get; }

    /// <summary>Geometry/root eligibility only; the caller must also require an exact numeric request.</summary>
    public static bool Supports(PublicState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        for (int kind = 0; kind < 3; kind++)
        {
            var shape = state.Preset.Kinds[kind];
            int length = kind + 2;
            if (
                !(
                    (shape.Height == 1 && shape.Width == length)
                    || (shape.Width == 1 && shape.Height == length)
                )
            )
                return false;
        }
        var remaining = state.Remaining;
        var root = new CudaRootSpec(remaining[0], remaining[1], remaining[2]);
        foreach (var supported in supportedRoots)
            if (root == supported)
                return true;
        return false;
    }

    public static CudaGraphCatalog CreateDefault(
        long maxCompilerBytes = 1L << 30,
        long maxRetainedBytes = 512L << 20,
        CancellationToken cancellationToken = default
    ) =>
        new(
            new Preset("cuda-route-geometry/v1"u8, new(1, 2, 0), new(1, 3, 0), new(1, 4, 0)),
            supportedRoots,
            cancellationToken: cancellationToken,
            maxCompilerBytes: maxCompilerBytes,
            maxRetainedBytes: maxRetainedBytes
        );

    public CudaGraph Get(CudaRootSpec root)
    {
        foreach (var graph in graphs)
            if (graph.RootSpec == root)
                return graph;
        throw new ArgumentException("The CUDA root is not in this catalog.", nameof(root));
    }

    public CudaGraphCatalog(
        Preset geometryPreset,
        ReadOnlySpan<CudaRootSpec> roots,
        ulong available = Cells.All,
        int maxStates = 4_000_000,
        int maxEdges = 16_000_000,
        long maxCompilerBytes = 1L << 30,
        long maxRetainedBytes = 512L << 20,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(geometryPreset);
        Cells.Validate(available);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStates);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEdges);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCompilerBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetainedBytes);
        if (roots.IsEmpty || roots.Length > 14)
            throw new ArgumentException(
                "One to fourteen unique CUDA roots are required.",
                nameof(roots)
            );
        cancellationToken.ThrowIfCancellationRequested();
        const long geometryCharge = 64L << 10;
        if (maxCompilerBytes < TypedGraph.BuildFixedBytes || maxRetainedBytes < geometryCharge)
            throw new SamplerLimitException("CUDA graph byte budget exceeded.");
        for (int i = 0; i < roots.Length; i++)
        {
            var root = roots[i];
            Preset.ValidateKinds([
                geometryPreset.Kinds[0] with
                {
                    Count = root.R0,
                },
                geometryPreset.Kinds[1] with
                {
                    Count = root.R1,
                },
                geometryPreset.Kinds[2] with
                {
                    Count = root.R2,
                },
            ]);
            for (int j = 0; j < i; j++)
                if (roots[j] == root)
                    throw new ArgumentException("Duplicate CUDA root.", nameof(roots));
        }
        Available = available;
        Geometry = new(geometryPreset);
        var masks = new ulong[Geometry.Placements.Length];
        var kinds = new byte[masks.Length];
        for (int i = 0; i < masks.Length; i++)
        {
            masks[i] = Geometry.Placements[i].Mask;
            kinds[i] = checked((byte)Geometry.Placements[i].Kind);
        }
        var builder = new TypedGraph.Builder(
            Geometry,
            maxStates,
            maxEdges,
            maxCompilerBytes,
            cancellationToken
        );
        var rootIds = new int[roots.Length];
        for (int i = 0; i < roots.Length; i++)
        {
            rootIds[i] = builder.Visit(
                0,
                GeometryCatalog.ToScan(Cells.All ^ available),
                roots[i].Packed
            );
            if (rootIds[i] < 0)
                throw new ArgumentException(
                    "A CUDA root has no legal completed boards.",
                    nameof(roots)
                );
        }
        SharedNodeCount = builder.Nodes.Count;
        SharedEdgeCount = builder.Edges.Count;
        graphs = new CudaGraph[roots.Length];
        long retained = geometryCharge;
        long peak = builder.EstimatedBytes;
        for (int i = 0; i < roots.Length; i++)
        {
            graphs[i] = Compact(
                builder,
                rootIds[i],
                roots[i],
                masks,
                kinds,
                retained,
                maxCompilerBytes,
                maxRetainedBytes,
                ref peak,
                cancellationToken
            );
            retained = checked(retained + graphs[i].RetainedBytes);
        }
        RetainedBytes = retained;
        PeakEstimatedBytes = peak;
    }

    private static CudaGraph Compact(
        TypedGraph.Builder builder,
        int rootId,
        CudaRootSpec spec,
        ulong[] masks,
        byte[] kinds,
        long retained,
        long maxCompilerBytes,
        long maxRetainedBytes,
        ref long peak,
        CancellationToken cancellationToken
    )
    {
        // Conservatively reserve for reachability, remap, ordering and certificate workspace.
        long scratch = checked(4096L + builder.Nodes.Count * 41L + masks.Length * 16L);
        CheckBytes(builder.EstimatedBytes, retained, scratch, maxCompilerBytes, ref peak);
        var map = new int[builder.Nodes.Count];
        int nodeCount = 0,
            edgeCount = 0,
            placementEdgeCount = 0;
        Span<int> layerCounts = stackalloc int[46];
        layerCounts.Clear();
        void Mark(int id)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (map[id] != 0)
                return;
            map[id] = -1;
            nodeCount++;
            var node = builder.Nodes[id];
            edgeCount = checked(edgeCount + node.EdgeCount);
            for (int edgeId = node.EdgeStart; edgeId < node.EdgeStart + node.EdgeCount; edgeId++)
            {
                var edge = builder.Edges[edgeId];
                if (edge.PlacementId >= 0)
                    placementEdgeCount++;
                Mark(edge.To);
            }
        }
        Mark(rootId);
        long graphCharge = checked(
            4096L
            + (nodeCount + 1L) * 8
            + edgeCount * 20L
            + placementEdgeCount * 4L
            + (masks.Length + 1L) * 4
        );
        if (retained > maxRetainedBytes - graphCharge)
            throw new SamplerLimitException("CUDA retained graph budget exceeded.");
        CheckBytes(
            builder.EstimatedBytes,
            checked(retained + graphCharge),
            scratch,
            maxCompilerBytes,
            ref peak
        );
        for (int id = 0; id < map.Length; id++)
            if (map[id] != 0)
                layerCounts[builder.Positions[id]]++;
        var layerOffsets = new int[47];
        for (int layer = 0; layer < 46; layer++)
            layerOffsets[layer + 1] = checked(layerOffsets[layer] + layerCounts[layer]);
        Span<int> cursor = stackalloc int[46];
        layerOffsets.AsSpan(0, 46).CopyTo(cursor);
        var ordered = new int[nodeCount];
        for (int id = 0; id < map.Length; id++)
            if (map[id] != 0)
            {
                int local = cursor[builder.Positions[id]]++;
                ordered[local] = id;
                map[id] = local;
            }
        if (map[rootId] != 0 || ordered[^1] != 0)
            throw new ArithmeticException("CUDA graph root/terminal layering is inconsistent.");
        var offsets = new int[nodeCount + 1];
        var to = new int[edgeCount];
        var placement = new int[edgeCount];
        var outgoingFrom = new int[edgeCount];
        var incomingOffsets = new int[nodeCount + 1];
        var from = new int[edgeCount];
        var incomingPlacement = new int[edgeCount];
        var placementOffsets = new int[masks.Length + 1];
        var placementEdgeIds = new int[placementEdgeCount];
        int next = 0;
        for (int local = 0; local < nodeCount; local++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            offsets[local] = next;
            var node = builder.Nodes[ordered[local]];
            for (int id = node.EdgeStart; id < node.EdgeStart + node.EdgeCount; id++)
            {
                var edge = builder.Edges[id];
                int child = map[edge.To];
                if (child <= local)
                    throw new ArithmeticException("CUDA graph is not topologically layered.");
                to[next] = child;
                placement[next] = edge.PlacementId;
                outgoingFrom[next++] = local;
                incomingOffsets[child + 1]++;
                if (edge.PlacementId >= 0)
                    placementOffsets[edge.PlacementId + 1]++;
            }
        }
        offsets[nodeCount] = next;
        for (int i = 1; i < incomingOffsets.Length; i++)
            incomingOffsets[i] = checked(incomingOffsets[i] + incomingOffsets[i - 1]);
        for (int i = 1; i < placementOffsets.Length; i++)
            placementOffsets[i] = checked(placementOffsets[i] + placementOffsets[i - 1]);
        // Incoming slots need one cursor per node; reuse the no-longer-needed shared remap.
        incomingOffsets.AsSpan(0, nodeCount).CopyTo(map);
        Span<int> placementCursor = stackalloc int[masks.Length];
        placementOffsets.AsSpan(0, masks.Length).CopyTo(placementCursor);
        for (int edge = 0; edge < edgeCount; edge++)
        {
            int incoming = map[to[edge]]++;
            from[incoming] = outgoingFrom[edge];
            incomingPlacement[incoming] = placement[edge];
            if (placement[edge] >= 0)
                placementEdgeIds[placementCursor[placement[edge]]++] = edge;
        }
        UInt128 total = Certify(
            offsets,
            to,
            placement,
            ordered,
            builder,
            masks.Length,
            cancellationToken
        );
        return new(
            spec,
            offsets,
            to,
            placement,
            outgoingFrom,
            incomingOffsets,
            from,
            incomingPlacement,
            layerOffsets,
            placementOffsets,
            placementEdgeIds,
            masks,
            kinds,
            total,
            checked(total * Cells.Count)
        );
    }

    private static void CheckBytes(
        long builderBytes,
        long retained,
        long scratch,
        long maxCompilerBytes,
        ref long peak
    )
    {
        long estimate = checked(builderBytes + retained + scratch);
        if (estimate > maxCompilerBytes)
            throw new SamplerLimitException("CUDA compiler byte budget exceeded.");
        if (estimate > peak)
            peak = estimate;
    }

    internal static UInt128 Certify(
        int[] offsets,
        int[] to,
        int[] placement,
        int[] ordered,
        TypedGraph.Builder builder,
        int placementCount,
        CancellationToken cancellationToken
    )
    {
        // Every reachable node has at least one suffix, so its prefix cannot exceed the root total.
        return builder.Suffix[ordered[0]] <= ulong.MaxValue
            ? Certify<ulong>(
                offsets,
                to,
                placement,
                ordered,
                builder,
                placementCount,
                cancellationToken
            )
            : Certify<UInt128>(
                offsets,
                to,
                placement,
                ordered,
                builder,
                placementCount,
                cancellationToken
            );
    }

    private static UInt128 Certify<T>(
        int[] offsets,
        int[] to,
        int[] placement,
        int[] ordered,
        TypedGraph.Builder builder,
        int placementCount,
        CancellationToken cancellationToken
    )
        where T : unmanaged, IBinaryInteger<T>
    {
        var prefix = new T[ordered.Length];
        var masses = new UInt128[placementCount];
        for (int node = ordered.Length - 2; node >= 0; node--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UInt128 suffix = 0;
            for (int edge = offsets[node]; edge < offsets[node + 1]; edge++)
                suffix = checked(suffix + builder.Suffix[ordered[to[edge]]]);
            if (suffix != builder.Suffix[ordered[node]])
                throw new ArithmeticException(
                    "CUDA compact suffix differs from shared exact build."
                );
        }
        UInt128 total = builder.Suffix[ordered[0]];
        prefix[0] = T.One;
        for (int node = 0; node < ordered.Length; node++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UInt128 suffix = builder.Suffix[ordered[node]];
            UInt128 before = UInt128.CreateChecked(prefix[node]);
            if (suffix > total || before > total || checked(before * suffix) > total)
                throw new ArithmeticException("CUDA path-count certificate failed.");
            for (int edge = offsets[node]; edge < offsets[node + 1]; edge++)
            {
                int child = to[edge];
                prefix[child] = checked(prefix[child] + prefix[node]);
                UInt128 mass = checked(before * builder.Suffix[ordered[child]]);
                if (mass > total)
                    throw new ArithmeticException("CUDA edge-product certificate failed.");
                if (placement[edge] >= 0)
                {
                    int id = placement[edge];
                    masses[id] = checked(masses[id] + mass);
                    if (masses[id] > total)
                        throw new ArithmeticException("CUDA placement-sum certificate failed.");
                }
            }
        }
        if (UInt128.CreateChecked(prefix[^1]) != total)
            throw new ArithmeticException("CUDA prefix/suffix totals differ.");
        // A typed board occupies at most 45 cells, bounding every nonnegative feature partial by 45N.
        _ = checked(total * Cells.Count);
        return total;
    }
}
