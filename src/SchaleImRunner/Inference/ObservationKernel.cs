using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

public interface IObservationKernel
{
    ReadOnlySpan<byte> NumericProfile { get; }
    ObservationBundle Evaluate(
        PublicState state,
        WorkerArena arena,
        CancellationToken cancellationToken = default
    );
}

public sealed record ObservationEligibility(
    ExactAnalysis Parent,
    int MemoNodes,
    int PositiveNodes,
    bool UsesWideLogicalCount,
    bool IsExact
);

internal abstract class CudaPreparation
{
    public ObservationEligibility Eligibility { get; }

    private CudaPreparation(ObservationEligibility eligibility) => Eligibility = eligibility;

    internal sealed class Cpu(ObservationEligibility eligibility, ObservationBundle bundle)
        : CudaPreparation(eligibility)
    {
        public ObservationBundle Bundle { get; } = bundle;
    }

    internal sealed class Mixed(ObservationEligibility eligibility, CudaMixedGraph graph)
        : CudaPreparation(eligibility)
    {
        public CudaMixedGraph Graph { get; } = graph;
    }

    internal sealed class Exact(ObservationEligibility eligibility) : CudaPreparation(eligibility);
}

public sealed class ObservationKernel : IObservationKernel
{
    ReadOnlySpan<byte> IObservationKernel.NumericProfile => NumericProfile;
    public const long LogicalWorkspaceBytes = 128L * 1024 * 1024;
    public static ReadOnlySpan<byte> NumericProfile => "mixed-fma-v1"u8;

    public static bool IsExactBranch(
        int remaining,
        UInt128 total,
        bool logicalWide,
        int memoNodes,
        int positiveNodes
    ) => Classify(remaining, total, logicalWide, memoNodes, positiveNodes) != ChildPrecision.Mixed;

    private enum ChildPrecision
    {
        RecomputeExact,
        Integer,
        Mixed,
    }

    private static ChildPrecision Classify(
        int remaining,
        UInt128 total,
        bool logicalWide,
        int memoNodes,
        int positiveNodes
    )
    {
        if (remaining <= 1 || logicalWide || !FitsLogicalWorkspace(memoNodes, positiveNodes, 4))
            return ChildPrecision.RecomputeExact;
        return total <= uint.MaxValue ? ChildPrecision.Integer : ChildPrecision.Mixed;
    }

    private static ChildPrecision Classify(PublicState state, Work work, ExactAnalysis parent) =>
        Classify(
            state.RemainingCount,
            parent.Total,
            work.LogicallyWide,
            work.ParentMemoNodes,
            work.PositiveNodes
        );

    public static bool FitsLogicalWorkspace(
        int parentMemoNodes,
        int positiveNodes,
        int elementBytes
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(parentMemoNodes);
        ArgumentOutOfRangeException.ThrowIfNegative(positiveNodes);
        if (elementBytes is not (4 or 8))
            throw new ArgumentOutOfRangeException(nameof(elementBytes));
        long length = Math.Max(checked((long)positiveNodes * 48), 16);
        ulong rounded = BitOperations.RoundUpToPowerOf2((ulong)length);
        return (long)parentMemoNodes * 48 * elementBytes * 2 <= LogicalWorkspaceBytes
            && rounded <= (ulong)(LogicalWorkspaceBytes / (2 * elementBytes));
    }

    public ObservationBundle Evaluate(
        PublicState state,
        WorkerArena arena,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(arena);
        bool mayRetry = arena.RetainedBytes != 0;
        while (true)
        {
            try
            {
                return EvaluateOnce(state, arena, cancellationToken);
            }
            catch (ObservationResourceLimitException) when (mayRetry)
            {
                mayRetry = false;
                arena.PrepareColdRetry();
            }
        }
    }

    private static ObservationBundle EvaluateOnce(
        PublicState state,
        WorkerArena arena,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(arena);
        arena.Begin();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var work = new Work(state, arena, cancellationToken);
            var parent = work.Analyze();
            return FinishCpu(
                state,
                arena,
                work,
                parent,
                Classify(state, work, parent),
                cancellationToken
            );
        }
        finally
        {
            arena.Reset();
        }
    }

    private static ObservationBundle FinishCpu(
        PublicState state,
        WorkerArena arena,
        Work work,
        ExactAnalysis parent,
        ChildPrecision precision,
        CancellationToken cancellationToken
    )
    {
        arena.Reserve(checked((long)(parent.Candidates.Length + 45) * 832));
        if (state.RemainingCount == 0)
            return new(state, parent, [], []);
        switch (precision)
        {
            case ChildPrecision.Integer:
                return work.Children<uint>(parent);
            case ChildPrecision.Mixed:
                return work.Children<float>(parent);
        }
        // This is the defined logical workspace/wide fallback, never an allocation-failure fallback.
        var hits = new HitObservation[parent.Candidates.Length];
        for (int p = 0; p < hits.Length; p++)
        {
            var placement = parent.Candidates[p].Placement;
            arena.Memo.Clear();
            long checkpoint = arena.TemporaryBytes;
            var child = new Work(
                state.Observe(Cells.First(placement.Mask), placement),
                arena,
                cancellationToken
            ).Analyze(retainGraph: false, expectedTotal: parent.Candidates[p].Mass);
            hits[p] = new(placement, child.ToChildSummary());
            arena.ReleaseTemporary(checkpoint);
        }
        var misses = new List<MissObservation>();
        ulong pending = parent.G;
        while (pending != 0)
        {
            int cell = BitOperations.TrailingZeroCount(pending);
            pending &= pending - 1;
            if (parent.Hits[cell] == parent.Total)
                continue;
            arena.Memo.Clear();
            long checkpoint = arena.TemporaryBytes;
            var child = new Work(state.Observe(cell, null), arena, cancellationToken).Analyze(
                retainGraph: false,
                expectedTotal: parent.Total - parent.Hits[cell]
            );
            misses.Add(new(cell, child.ToChildSummary()));
            arena.ReleaseTemporary(checkpoint);
        }
        return new(
            state,
            parent,
            hits,
            misses.ToArray(),
            work.ParentMemoNodes,
            work.Nodes.Length,
            work.LogicallyWide
        );
    }

    public static ExactAnalysis AnalyzeParent(
        PublicState state,
        WorkerArena arena,
        CancellationToken cancellationToken = default
    ) =>
        AnalyzeEligibility(
            state,
            arena,
            retainGraph: false,
            cancellationToken: cancellationToken
        ).Parent;

    public static ObservationEligibility AnalyzeEligibility(
        PublicState state,
        WorkerArena arena,
        CancellationToken cancellationToken = default
    ) => AnalyzeEligibility(state, arena, retainGraph: true, cancellationToken: cancellationToken);

    private static ObservationEligibility AnalyzeEligibility(
        PublicState state,
        WorkerArena arena,
        bool retainGraph,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(arena);
        bool mayRetry = arena.RetainedBytes != 0;
        while (true)
        {
            try
            {
                return AnalyzeEligibilityOnce(state, arena, retainGraph, cancellationToken);
            }
            catch (ObservationResourceLimitException) when (mayRetry)
            {
                mayRetry = false;
                arena.PrepareColdRetry();
            }
        }
    }

    private static ObservationEligibility AnalyzeEligibilityOnce(
        PublicState state,
        WorkerArena arena,
        bool retainGraph,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(arena);
        arena.Begin();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var work = new Work(state, arena, cancellationToken);
            ExactAnalysis parent = work.Analyze(retainGraph);
            return new(
                parent,
                work.ParentMemoNodes,
                work.PositiveNodes,
                work.LogicallyWide,
                IsExactBranch(
                    state.RemainingCount,
                    parent.Total,
                    work.LogicallyWide,
                    work.ParentMemoNodes,
                    work.PositiveNodes
                )
            );
        }
        finally
        {
            arena.Reset();
        }
    }

    internal static CudaMixedGraph CreateMixedGraph(
        PublicState state,
        WorkerArena arena,
        CancellationToken token
    ) =>
        PrepareCuda(state, arena, token: token) is CudaPreparation.Mixed mixed
            ? mixed.Graph
            : throw new ArgumentException("The request does not use the FP32 branch.");

    internal static CudaPreparation PrepareCuda(
        PublicState state,
        WorkerArena arena,
        int cpuNodeThreshold = 0,
        CancellationToken token = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cpuNodeThreshold);
        bool mayRetry = arena.RetainedBytes != 0;
        while (true)
        {
            try
            {
                return PrepareCudaOnce(state, arena, cpuNodeThreshold, token);
            }
            catch (ObservationResourceLimitException) when (mayRetry)
            {
                mayRetry = false;
                arena.PrepareColdRetry();
            }
        }
    }

    private static CudaPreparation PrepareCudaOnce(
        PublicState state,
        WorkerArena arena,
        int cpuNodeThreshold,
        CancellationToken token
    )
    {
        arena.Begin();
        try
        {
            token.ThrowIfCancellationRequested();
            var work = new Work(state, arena, token);
            var parent = work.Analyze();
            ChildPrecision precision = Classify(state, work, parent);
            bool exact = precision != ChildPrecision.Mixed;
            var eligibility = new ObservationEligibility(
                parent,
                work.ParentMemoNodes,
                work.Nodes.Length,
                work.LogicallyWide,
                exact
            );
            if (work.Nodes.Length < cpuNodeThreshold && precision != ChildPrecision.RecomputeExact)
                return new CudaPreparation.Cpu(
                    eligibility,
                    FinishCpu(state, arena, work, parent, precision, token)
                );
            return exact
                ? new CudaPreparation.Exact(eligibility)
                : new CudaPreparation.Mixed(eligibility, work.Snapshot(parent));
        }
        finally
        {
            arena.Reset();
        }
    }

    internal static ObservationBundle BindMixed(CudaMixedGraph graph, float[] rows)
    {
        var parent = graph.Parent;
        var hits = new HitObservation[parent.Candidates.Length];
        for (int p = 0; p < hits.Length; p++)
        {
            var candidate = parent.Candidates[p];
            int id = graph.CandidateIds[p];
            hits[p] = new(
                candidate.Placement,
                Work.MakeSummary<float>(rows.AsSpan(id * 45, 45), candidate.Mass, true)
            );
        }
        var misses = new List<MissObservation>();
        Span<float> miss = stackalloc float[45];
        ulong pending = parent.G;
        while (pending != 0)
        {
            int cell = BitOperations.TrailingZeroCount(pending);
            pending &= pending - 1;
            UInt128 total = parent.Total - parent.Hits[cell];
            if (total == 0)
                continue;
            for (int c = 0; c < 45; c++)
                miss[c] = (float)(ulong)parent.Hits[c];
            for (int p = 0; p < parent.Candidates.Length; p++)
            {
                var candidate = parent.Candidates[p];
                if ((candidate.Placement.Mask & (1UL << cell)) == 0)
                    continue;
                var row = rows.AsSpan(graph.CandidateIds[p] * 45, 45);
                for (int c = 0; c < 45; c++)
                    miss[c] -= row[c];
                ulong mask = candidate.Placement.Mask;
                float mass = (float)(ulong)candidate.Mass;
                while (mask != 0)
                {
                    int c = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1;
                    miss[c] -= mass;
                }
            }
            misses.Add(new(cell, Work.MakeSummary<float>(miss, total, true)));
        }
        return new(
            graph.State,
            parent,
            hits,
            misses.ToArray(),
            graph.MemoNodes,
            graph.NodeCount,
            false
        );
    }

    private readonly record struct Edge(int To, int Placement);

    private sealed class Work
    {
        private readonly PublicState state;
        private readonly WorkerArena arena;
        private readonly CancellationToken token;
        private readonly GeometryCatalog geometry;
        private readonly ulong available;
        private readonly int area0,
            area1,
            area2;
        private readonly List<Edge> edges = [];
        private int[] offsets = [];
        private UInt128[] ways = [];
        private UInt128[] suffixCounts = [];

        private UInt128 Completions(Edge edge) => edge.To < 0 ? 1 : suffixCounts[edge.To];

        internal ObservationNode[] Nodes { get; private set; } = [];
        internal int PositiveNodes { get; private set; }
        internal int ParentMemoNodes { get; private set; }
        internal bool LogicallyWide { get; }
        private ObservationNode root;

        public Work(PublicState state, WorkerArena arena, CancellationToken token)
        {
            this.state = state;
            this.arena = arena;
            this.token = token;
            arena.Reserve(65536 + 128);
            geometry = arena.Geometry(state.Preset);
            area0 = state.Preset.Kinds[0].Height * state.Preset.Kinds[0].Width;
            area1 = state.Preset.Kinds[1].Height * state.Preset.Kinds[1].Width;
            area2 = state.Preset.Kinds[2].Height * state.Preset.Kinds[2].Width;
            available = GeometryCatalog.ToScan(state.Unknown);
            UInt128 bound = 1;
            for (int kind = 0; kind < 3; kind++)
            {
                int n = 0;
                foreach (var p in geometry.Placements)
                    if (p.Kind == kind && (p.Mask & ~state.Unknown) == 0)
                        n++;
                int k = state.Remaining[kind];
                UInt128 combinations = 1;
                if (k > n)
                {
                    bound = 0;
                    break;
                }
                for (int i = 1; i <= Math.Min(k, n - k); i++)
                    combinations = checked(combinations * (uint)(n - i + 1)) / (uint)i;
                if (combinations != 0 && bound > ulong.MaxValue / combinations)
                {
                    bound = (UInt128)ulong.MaxValue + 1;
                    break;
                }
                bound *= combinations;
            }
            LogicallyWide = bound > ulong.MaxValue;
            root = Normalize(
                new(0, state.Remaining[0] | state.Remaining[1] << 6 | state.Remaining[2] << 12, 0)
            );
        }

        private ObservationNode Normalize(ObservationNode node)
        {
            int position = Math.Min(
                Cells.Count,
                BitOperations.TrailingZeroCount(
                    available & ~node.Occupied & (Cells.All << node.Position)
                )
            );
            return node with
            {
                Position = (byte)position,
                Occupied = node.Occupied & (Cells.All << position),
            };
        }

        private ObservationNode Next(ObservationNode node, ulong occupied, int kind = -1) =>
            Normalize(
                new(
                    occupied,
                    node.Counts - (kind < 0 ? 0 : 1 << (kind * 6)),
                    (byte)(node.Position + 1)
                )
            );

        private UInt128 Count(ObservationNode node)
        {
            token.ThrowIfCancellationRequested();
            if (node.Counts == 0)
                return 1;
            if (node.Position == Cells.Count)
                return 0;
            {
                ref var cached = ref CollectionsMarshal.GetValueRefOrNullRef(arena.Memo, node);
                if (!Unsafe.IsNullRef(ref cached))
                    return cached.Count;
            }
            int area = node.Get(0) * area0 + node.Get(1) * area1 + node.Get(2) * area2;
            int free = BitOperations.PopCount(
                available & (Cells.All << node.Position) & ~node.Occupied
            );
            UInt128 count = 0;
            if (area <= free)
            {
                if (area < free)
                    count = Count(Next(node, node.Occupied));
                foreach (int id in geometry.AtPolicyAnchor(node.Position))
                {
                    var p = geometry.Placements[id];
                    ulong mask = geometry.ScanMasks[id];
                    if (
                        node.Get(p.Kind) != 0
                        && (mask & available) == mask
                        && (node.Occupied & mask) == 0
                    )
                        count = checked(count + Count(Next(node, node.Occupied | mask, p.Kind)));
                }
            }
            arena.Add(node, count);
            return count;
        }

        public ExactAnalysis Analyze(bool retainGraph = true, UInt128? expectedTotal = null)
        {
            UInt128 total = Count(root);
            ParentMemoNodes = arena.Memo.Count;
            ExactAnalysis.ValidateTotal(total, expectedTotal);
            if (root.Counts == 0)
                return new(total, [], new UInt128[Cells.Count], 0, 0);
            Span<int> sizes = stackalloc int[Cells.Count];
            sizes.Clear();
            foreach (var entry in arena.Memo)
                if (entry.Value.Count != 0)
                    sizes[entry.Key.Position]++;
            Span<int> starts = stackalloc int[Cells.Count];
            int length = 0;
            for (int p = 0; p < Cells.Count; p++)
            {
                starts[p] = length;
                length += sizes[p];
            }
            arena.Reserve(checked((long)length * 176 + (long)geometry.Placements.Length * 1024));
            PositiveNodes = length;
            Nodes = retainGraph
                ? new ObservationNode[length]
                : ArrayPool<ObservationNode>.Shared.Rent(length);
            try
            {
                if (retainGraph)
                    suffixCounts = new UInt128[length];
                // Positive nodes already have memo entries; keep their IDs there instead of a second hash table.
                foreach (var entry in arena.Memo)
                    if (entry.Value.Count != 0)
                    {
                        int index = starts[entry.Key.Position]++;
                        Nodes[index] = entry.Key;
                        if (retainGraph)
                            suffixCounts[index] = entry.Value.Count;
                        CollectionsMarshal.GetValueRefOrNullRef(arena.Memo, entry.Key).Index =
                            index;
                    }
                if (retainGraph)
                    offsets = new int[length + 1];
                ways = retainGraph ? new UInt128[length] : ArrayPool<UInt128>.Shared.Rent(length);
                if (!retainGraph)
                    ways.AsSpan(0, length).Clear();
                ways[arena.Memo[root].Index] = 1;
                // max: 228*16 = 3648 bytes
                Span<UInt128> masses = stackalloc UInt128[geometry.Placements.Length];
                masses.Clear();
                int currentNode = 0;
                for (; currentNode < length; currentNode++)
                {
                    token.ThrowIfCancellationRequested();
                    var node = Nodes[currentNode];
                    UInt128 prefix = ways[currentNode];
                    Add(Next(node, node.Occupied), -1, masses, prefix);
                    foreach (int id in geometry.AtPolicyAnchor(node.Position))
                    {
                        var p = geometry.Placements[id];
                        ulong mask = geometry.ScanMasks[id];
                        if (
                            node.Get(p.Kind) != 0
                            && (mask & available) == mask
                            && (node.Occupied & mask) == 0
                        )
                            Add(Next(node, node.Occupied | mask, p.Kind), id, masses, prefix);
                    }
                    if (retainGraph)
                        offsets[currentNode + 1] = edges.Count;
                }
                void Add(ObservationNode child, int placement, Span<UInt128> masses, UInt128 prefix)
                {
                    token.ThrowIfCancellationRequested();
                    UInt128 count;
                    int to;
                    if (child.Counts == 0)
                    {
                        count = 1;
                        to = -1;
                    }
                    else
                    {
                        ref var cached = ref CollectionsMarshal.GetValueRefOrNullRef(
                            arena.Memo,
                            child
                        );
                        if (!Unsafe.IsNullRef(ref cached))
                        {
                            count = cached.Count;
                            to = cached.Index;
                        }
                        else
                        {
                            count = Count(child);
                            to = count == 0 ? -1 : arena.Memo[child].Index;
                        }
                    }
                    if (count == 0)
                        return;
                    if (retainGraph)
                    {
                        arena.Reserve(32);
                        edges.Add(new(to, placement));
                    }
                    // Nodes are in scan order, so each prefix is final before its outgoing edges.
                    if (placement >= 0)
                        masses[placement] = checked(masses[placement] + checked(prefix * count));
                    if (to >= 0)
                        ways[to] = checked(ways[to] + prefix);
                }
                // max: 228*32 = 7296 bytes
                Span<CandidateMass> candidates =
                    stackalloc CandidateMass[geometry.Placements.Length];
                int candidateCount = 0;
                var hits = new UInt128[Cells.Count];
                ulong w = 0;
                for (int p = 0; p < masses.Length; p++)
                    if (masses[p] != 0)
                    {
                        var placement = geometry.Placements[p];
                        candidates[candidateCount++] = new(placement, masses[p]);
                        w |= placement.Mask;
                        ulong mask = placement.Mask;
                        while (mask != 0)
                        {
                            int c = BitOperations.TrailingZeroCount(mask);
                            mask &= mask - 1;
                            hits[c] = checked(hits[c] + masses[p]);
                        }
                    }
                ulong g = w;
                if (state.RemainingCount == 1)
                {
                    ulong a = w;
                    while (a != 0)
                    {
                        int c = BitOperations.TrailingZeroCount(a);
                        a &= a - 1;
                        ulong b = w & ~(1UL << c);
                        while (b != 0)
                        {
                            int d = BitOperations.TrailingZeroCount(b);
                            b &= b - 1;
                            bool subset = true,
                                strict = false;
                            foreach (var p in candidates[..candidateCount])
                            {
                                bool hc = (p.Placement.Mask & (1UL << c)) != 0,
                                    hd = (p.Placement.Mask & (1UL << d)) != 0;
                                if (hc && !hd)
                                {
                                    subset = false;
                                    break;
                                }
                                strict |= hd && !hc;
                            }
                            if (subset && strict)
                            {
                                g &= ~(1UL << c);
                                break;
                            }
                        }
                    }
                }
                return new(total, candidates[..candidateCount].ToArray(), hits, w, g);
            }
            finally
            {
                if (!retainGraph)
                {
                    ArrayPool<ObservationNode>.Shared.Return(Nodes);
                    Nodes = [];
                    if (ways.Length != 0)
                    {
                        ArrayPool<UInt128>.Shared.Return(ways);
                        ways = [];
                    }
                }
            }
        }

        internal CudaMixedGraph Snapshot(ExactAnalysis parent)
        {
            var to = new int[edges.Count];
            var placement = new int[edges.Count];
            var from = new int[edges.Count];
            var completions = new ulong[edges.Count];
            var counts = new ulong[ways.Length];
            var layers = new int[46];
            for (int i = 0; i < Nodes.Length; i++)
            {
                layers[Nodes[i].Position + 1]++;
                counts[i] = checked((ulong)ways[i]);
                for (int e = offsets[i]; e < offsets[i + 1]; e++)
                {
                    from[e] = i;
                    to[e] = edges[e].To;
                    placement[e] = edges[e].Placement;
                    completions[e] = checked((ulong)Completions(edges[e]));
                    if (to[e] >= 0 && Nodes[to[e]].Position <= Nodes[i].Position)
                        ThrowHelper.ThrowIfInvalidOperation(
                            "Mixed CUDA graph has a same-layer dependency."
                        );
                }
            }
            for (int i = 1; i < layers.Length; i++)
                layers[i] += layers[i - 1];
            var masks = new ulong[geometry.Placements.Length];
            for (int p = 0; p < masks.Length; p++)
                masks[p] = geometry.Placements[p].Mask;
            var candidateIds = new int[parent.Candidates.Length];
            for (int p = 0; p < candidateIds.Length; p++)
                candidateIds[p] = geometry.Placements.IndexOf(parent.Candidates[p].Placement);
            return new(
                state,
                parent,
                ParentMemoNodes,
                offsets,
                to,
                placement,
                from,
                completions,
                counts,
                layers,
                masks,
                candidateIds
            );
        }

        public ObservationBundle Children<T>(ExactAnalysis parent)
            where T : unmanaged, INumber<T>
        {
            bool approximate = typeof(T) == typeof(float);
            int length = checked(Nodes.Length * 48),
                rounded = checked((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(length, 16)));
            var suffix = arena.Scratch<T>(0, rounded);
            var prefix = arena.Scratch<T>(1, rounded);
            var hitRows = arena.Scratch<T>(2, geometry.Placements.Length * 48);
            for (int i = Nodes.Length - 1; i >= 0; i--)
            {
                token.ThrowIfCancellationRequested();
                var row = suffix.AsSpan(i * 48, 48);
                for (int e = offsets[i]; e < offsets[i + 1]; e++)
                {
                    var edge = edges[e];
                    if (edge.To >= 0)
                        AddRow(row, suffix.AsSpan(edge.To * 48, 48), T.One);
                    if (edge.Placement >= 0)
                        AddMask(
                            row,
                            geometry.Placements[edge.Placement].Mask,
                            T.CreateChecked(ulong.CreateChecked(Completions(edge)))
                        );
                }
            }
            for (int i = 0; i < Nodes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                T count = approximate
                    ? T.CreateChecked(ulong.CreateChecked(ways[i]))
                    : T.CreateChecked(ways[i]);
                var before = prefix.AsSpan(i * 48, 48);
                for (int e = offsets[i]; e < offsets[i + 1]; e++)
                {
                    var edge = edges[e];
                    if (edge.Placement >= 0)
                    {
                        var hit = hitRows.AsSpan(edge.Placement * 48, 48);
                        AddRow(
                            hit,
                            before,
                            T.CreateChecked(ulong.CreateChecked(Completions(edge)))
                        );
                        if (edge.To >= 0)
                            AddRow(hit, suffix.AsSpan(edge.To * 48, 48), count);
                    }
                    if (edge.To < 0)
                        continue;
                    var after = prefix.AsSpan(edge.To * 48, 48);
                    AddRow(after, before, T.One);
                    if (edge.Placement >= 0)
                        AddMask(after, geometry.Placements[edge.Placement].Mask, count);
                }
            }
            var hits = new HitObservation[parent.Candidates.Length];
            for (int p = 0; p < hits.Length; p++)
            {
                var candidate = parent.Candidates[p];
                int id = geometry.Placements.IndexOf(candidate.Placement);
                hits[p] = new(
                    candidate.Placement,
                    MakeSummary(hitRows.AsSpan(id * 48, 48), candidate.Mass, approximate)
                );
            }
            var misses = new List<MissObservation>();
            Span<T> miss = stackalloc T[48];
            ulong pending = parent.G;
            while (pending != 0)
            {
                token.ThrowIfCancellationRequested();
                int cell = BitOperations.TrailingZeroCount(pending);
                pending &= pending - 1;
                UInt128 total = parent.Total - parent.Hits[cell];
                if (total == 0)
                    continue;
                for (int c = 0; c < Cells.Count; c++)
                    miss[c] = T.CreateChecked(ulong.CreateChecked(parent.Hits[c]));
                foreach (var candidate in parent.Candidates)
                {
                    if ((candidate.Placement.Mask & (1UL << cell)) == 0)
                        continue;
                    int id = geometry.Placements.IndexOf(candidate.Placement);
                    var row = hitRows.AsSpan(id * 48, 48);
                    for (int c = 0; c < Cells.Count; c++)
                        miss[c] = checked(miss[c] - row[c]);
                    ulong mask = candidate.Placement.Mask;
                    T mass = T.CreateChecked(ulong.CreateChecked(candidate.Mass));
                    while (mask != 0)
                    {
                        int c = BitOperations.TrailingZeroCount(mask);
                        mask &= mask - 1;
                        miss[c] = checked(miss[c] - mass);
                    }
                }
                misses.Add(new(cell, MakeSummary(miss, total, approximate)));
            }
            return new(
                state,
                parent,
                hits,
                misses.ToArray(),
                ParentMemoNodes,
                Nodes.Length,
                LogicallyWide
            );
        }

        private static void AddRow<T>(Span<T> target, ReadOnlySpan<T> source, T scale)
            where T : unmanaged, INumber<T>
        {
            int c = 0;
            if (typeof(T) == typeof(float) && Vector256.IsHardwareAccelerated)
            {
                Span<float> destination = MemoryMarshal.Cast<T, float>(target);
                ReadOnlySpan<float> input = MemoryMarshal.Cast<T, float>(source);
                var factor = Vector256.Create(float.CreateChecked(scale));
                // Rows have 48 entries; include the zero padding to avoid a scalar tail.
                for (; c <= target.Length - Vector256<float>.Count; c += Vector256<float>.Count)
                    Vector256
                        .FusedMultiplyAdd(
                            Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(input), (nuint)c),
                            factor,
                            Vector256.LoadUnsafe(
                                ref MemoryMarshal.GetReference(destination),
                                (nuint)c
                            )
                        )
                        .StoreUnsafe(ref MemoryMarshal.GetReference(destination), (nuint)c);
            }
            for (; c < Cells.Count; c++)
                if (typeof(T) == typeof(float))
                    target[c] = T.CreateChecked(
                        MathF.FusedMultiplyAdd(
                            float.CreateChecked(source[c]),
                            float.CreateChecked(scale),
                            float.CreateChecked(target[c])
                        )
                    );
                else
                    target[c] = checked(target[c] + checked(source[c] * scale));
        }

        private static void AddMask<T>(Span<T> target, ulong mask, T mass)
            where T : INumber<T>
        {
            while (mask != 0)
            {
                int c = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                target[c] = checked(target[c] + mass);
            }
        }

        internal static ChildSummary MakeSummary<T>(
            ReadOnlySpan<T> row,
            UInt128 total,
            bool approximate
        )
            where T : INumber<T>
        {
            var hits = new UInt128[Cells.Count];
            for (int c = 0; c < Cells.Count; c++)
            {
                if (!approximate)
                {
                    hits[c] = UInt128.CreateChecked(row[c]);
                    continue;
                }
                double value = double.CreateChecked(row[c]);
                if (!double.IsFinite(value))
                    throw new ArithmeticException("Non-finite child hit count.");
                double rounded = Math.Round(value);
                hits[c] =
                    rounded <= 0 ? 0
                    : rounded >= (double)total ? total
                    : UInt128.CreateChecked(rounded);
            }
            return new(total, hits, approximate);
        }
    }
}
