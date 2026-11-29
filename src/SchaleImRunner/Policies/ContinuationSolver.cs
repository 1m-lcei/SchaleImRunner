using System.Numerics;
using System.Runtime.CompilerServices;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public readonly record struct ContinuationChoice(int Cell, UInt128 Cost);

public sealed record ContinuationFallback(
    ContinuationResource Resource,
    long Limit,
    long Requested,
    long EstimatedBytes,
    int NodeCount,
    int EdgeCount
);

public sealed class ContinuationResult
{
    private readonly ContinuationChoice[] choices;

    internal ContinuationResult(
        ContinuationChoice[] choices,
        int nodes,
        int edges,
        int analyses,
        int allocatedNodes,
        long estimatedBytes,
        long retainedEstimatedBytes,
        int peakLiveStateCount
    ) =>
        (
            this.choices,
            NodeCount,
            EdgeCount,
            AnalysisCount,
            AllocatedNodeCount,
            EstimatedBytes,
            RetainedEstimatedBytes,
            PeakLiveStateCount
        ) = (
            choices,
            nodes,
            edges,
            analyses,
            allocatedNodes,
            estimatedBytes,
            retainedEstimatedBytes,
            peakLiveStateCount
        );

    public ReadOnlySpan<ContinuationChoice> Choices => choices;
    public int NodeCount { get; }
    public int EdgeCount { get; }
    public int AnalysisCount { get; }
    public int AllocatedNodeCount { get; }

    /// <summary>
    /// Logical estimate: DAG peak on success, or the maximum of the failed-DAG snapshot and bounded workspace.
    /// Not a measurement or guarantee of process peak memory.
    /// </summary>
    public long EstimatedBytes { get; }
    public long RetainedEstimatedBytes { get; }
    public int PeakLiveStateCount { get; }
    public ContinuationFallback? Fallback { get; internal init; }
    public int CacheCapacity { get; internal init; }
    public long CacheHits { get; internal init; }
    public long CacheReplacements { get; internal init; }
    public long BoundedAnalysisCount { get; internal init; }
    public int CountCacheCapacity { get; internal init; }
    public long CountCacheHits { get; internal init; }
    public long CountCacheReplacements { get; internal init; }
    public long CountWorkspaceFallbacks { get; internal init; }
    public int BestCell
    {
        get
        {
            ContinuationChoice best = choices[0];
            foreach (ContinuationChoice choice in choices.AsSpan(1))
                if (choice.Cost < best.Cost || choice.Cost == best.Cost && choice.Cell < best.Cell)
                    best = choice;
            return best.Cell;
        }
    }
}

public enum ContinuationResource
{
    Nodes,
    Edges,
    Bytes,
}

public sealed class ContinuationResourceLimitException(
    ContinuationResource resource,
    long limit,
    long requested,
    long estimatedBytes,
    int nodeCount,
    int edgeCount
)
    : Exception(
        $"Continuation resource limit exceeded: Resource={resource}, Limit={limit}, Requested={requested}, EstimatedBytes={estimatedBytes}, NodeCount={nodeCount}, EdgeCount={edgeCount}."
    )
{
    public ContinuationResource Resource { get; } = resource;
    public long Limit { get; } = limit;
    public long Requested { get; } = requested;
    public long EstimatedBytes { get; } = estimatedBytes;
    public int NodeCount { get; } = nodeCount;
    public int EdgeCount { get; } = edgeCount;
}

public sealed class ContinuationSolver
{
    private const int SliceSize = 64;
    private const int SliceWindow = 8;
    private readonly CpuScheduler scheduler;
    private readonly int? graphNodeThreshold,
        graphEdgeThreshold;
    private readonly long? graphBytesThreshold;

    /// <summary>Graph thresholds select the exact recomputation path and size its caches; they do not limit the search.</summary>
    public ContinuationSolver(
        CpuScheduler scheduler,
        int? graphNodeThreshold = null,
        int? graphEdgeThreshold = null,
        long? graphBytesThreshold = null
    )
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ThrowHelper.ThrowIfNegativeOrZero(graphNodeThreshold);
        ThrowHelper.ThrowIfNegativeOrZero(graphEdgeThreshold);
        ThrowHelper.ThrowIfNegativeOrZero(graphBytesThreshold);

        (
            this.scheduler,
            this.graphNodeThreshold,
            this.graphEdgeThreshold,
            this.graphBytesThreshold
        ) = (scheduler, graphNodeThreshold, graphEdgeThreshold, graphBytesThreshold);
    }

    public Task<ContinuationResult> SolveAsync(
        PublicState root,
        ExactAnalysis parent,
        ReadOnlyMemory<int> topCells,
        CancellationToken cancellationToken = default
    ) => SolveBoundedAsync(root, parent, topCells, cancellationToken);

    private async Task<ContinuationResult> SolveGraphAsync(
        PublicState root,
        ExactAnalysis parent,
        int[] top,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentOutOfRangeException.ThrowIfLessThan(top.Length, 1, nameof(top));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(top.Length, Cells.Count, nameof(top));
        Work graph = await scheduler
            .RunAsync(
                (_, token) =>
                {
                    var work = new Work(
                        root,
                        parent,
                        top,
                        graphNodeThreshold,
                        graphEdgeThreshold,
                        graphBytesThreshold
                    );
                    work.Initialize(token);
                    return work;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        while (true)
        {
            Batch[] batches = await scheduler
                .RunAsync((_, token) => graph.TakeNextBatches(token), cancellationToken)
                .ConfigureAwait(false);
            if (batches.Length == 0)
                break;
            var tasks = new Task<ExactAnalysis[]>[batches.Length];
            for (int index = 0; index < batches.Length; index++)
            {
                Batch batch = batches[index];
                tasks[index] = scheduler.RunAsync(
                    (arena, token) =>
                    {
                        var packets = new ExactAnalysis[batch.States.Length];
                        for (int i = 0; i < packets.Length; i++)
                            packets[i] = ExactKernel.Analyze(batch.States[i], arena, token);
                        return packets;
                    },
                    cancellationToken
                );
            }
            ExactAnalysis[][] results = await Task.WhenAll(tasks).ConfigureAwait(false);
            for (int index = 0; index < batches.Length; index++)
            {
                int selected = index;
                await scheduler
                    .RunAsync(
                        (_, token) =>
                        {
                            graph.InstallAndExpand(batches[selected], results[selected], token);
                            return true;
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        while (true)
        {
            int[][] slices = await scheduler
                .RunAsync((_, token) => graph.TakeNextReductionSlices(token), cancellationToken)
                .ConfigureAwait(false);
            if (slices.Length == 0)
                break;
            var tasks = new Task<bool>[slices.Length];
            for (int index = 0; index < slices.Length; index++)
            {
                int[] ids = slices[index];
                tasks[index] = scheduler.RunAsync(
                    (_, token) =>
                    {
                        graph.Reduce(ids, token);
                        return true;
                    },
                    cancellationToken
                );
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        return await scheduler
            .RunAsync((_, token) => graph.Result(token), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ContinuationResult> SolveBoundedAsync(
        PublicState root,
        ExactAnalysis parent,
        ReadOnlyMemory<int> topCells,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(topCells.Length, 1, nameof(topCells));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            topCells.Length,
            Cells.Count,
            nameof(topCells)
        );
        return await SolveOwnedAsync(root, parent, topCells.ToArray(), cancellationToken)
            .ConfigureAwait(false);
    }

    // Owns the candidate array; its caller must not reuse it while the solver sorts and evaluates it.
    internal async Task<ContinuationResult> SolveOwnedAsync(
        PublicState root,
        ExactAnalysis parent,
        int[] top,
        CancellationToken cancellationToken = default
    )
    {
        var (Result, Failure) = await TryGraphAsync(root, parent, top, cancellationToken)
            .ConfigureAwait(false);
        if (Result is { } result)
            return result;
        return await scheduler
            .RunAsync(
                (arena, token) =>
                    // At most 45 misses per world, including every lower-count child state.
                    ContinuationCounter.FitsUInt64(root.Preset, Cells.Count)
                        ? new BoundedWork<ulong>(
                            root.Preset,
                            graphBytesThreshold ?? (2L << 30),
                            state => ExactKernel.Analyze(state, arena, token),
                            token
                        ).Solve(root, parent, top, Failure!)
                        : new BoundedWork<UInt128>(
                            root.Preset,
                            graphBytesThreshold ?? (2L << 30),
                            state => ExactKernel.Analyze(state, arena, token),
                            token
                        ).Solve(root, parent, top, Failure!),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<(ContinuationResult? Result, ContinuationFallback? Failure)> TryGraphAsync(
        PublicState root,
        ExactAnalysis parent,
        int[] top,
        CancellationToken token
    )
    {
        try
        {
            return (await SolveGraphAsync(root, parent, top, token).ConfigureAwait(false), null);
        }
        catch (ContinuationResourceLimitException error)
        {
            return (
                null,
                new(
                    error.Resource,
                    error.Limit,
                    error.Requested,
                    error.EstimatedBytes,
                    error.NodeCount,
                    error.EdgeCount
                )
            );
        }
    }

    private struct BoundedCacheEntry<T>
    {
        public ulong Key;
        public T Cost;
    }

    private sealed class BoundedWork<T>
        where T : unmanaged, IBinaryInteger<T>
    {
        private const long FixedBytes = 64L * 1024 * 1024;
        private readonly ContinuationCounter counter;
        private readonly CancellationToken token;
        private readonly BoundedCacheEntry<T>[] cache;
        private readonly long estimatedBytes;
        private long hits,
            replacements,
            analyses;
        private ulong[][] placements = [];

        public BoundedWork(
            Preset preset,
            long graphBytesThreshold,
            Func<PublicState, ExactAnalysis> parentFallback,
            CancellationToken token
        )
        {
            this.token = token;
            token.ThrowIfCancellationRequested();
            int entryBytes = Unsafe.SizeOf<BoundedCacheEntry<T>>();
            int minimum = entryBytes + ContinuationCounter.EntryBytes(preset);
            long available = Math.Max(graphBytesThreshold - FixedBytes, minimum);
            int slots = 1;
            // Share the reservation between continuation costs and exact suffix counts.
            while (slots < 32 * 1024 * 1024 && (long)slots * 2 <= available / (2 * entryBytes))
                slots *= 2;
            cache = new BoundedCacheEntry<T>[slots];
            counter = new(
                preset,
                available - (long)slots * entryBytes,
                fallback: parentFallback,
                token: token
            );
            estimatedBytes = FixedBytes + (long)slots * entryBytes + counter.CacheBytes;
        }

        public ContinuationResult Solve(
            PublicState root,
            ExactAnalysis parent,
            ReadOnlySpan<int> top,
            ContinuationFallback failure
        )
        {
            placements = new ulong[3][];
            for (int kind = 0; kind < 3; kind++)
                placements[kind] = Cells.Placements(
                    root.Preset.Kinds[kind].Height,
                    root.Preset.Kinds[kind].Width
                );
            var choices = new ContinuationChoice[top.Length];
            for (int i = 0; i < top.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                choices[i] = new(top[i], UInt128.CreateChecked(ActionCost(root, parent, top[i])));
            }
            Array.Sort(choices, static (a, b) => a.Cell.CompareTo(b.Cell));
            return new(
                choices,
                0,
                0,
                0,
                0,
                Math.Max(failure.EstimatedBytes, estimatedBytes),
                estimatedBytes,
                0
            )
            {
                Fallback = failure,
                CacheCapacity = cache.Length,
                CacheHits = hits,
                CacheReplacements = replacements,
                BoundedAnalysisCount = analyses,
                CountCacheCapacity = counter.CacheCapacity,
                CountCacheHits = counter.CacheHits,
                CountCacheReplacements = counter.CacheReplacements,
                CountWorkspaceFallbacks = counter.WorkspaceFallbacks,
            };
        }

        private ulong LocalKey(ulong unknown, int r0, int r1, int r2)
        {
            ulong support = 0;
            for (int kind = 0; kind < 3; kind++)
                if (
                    (
                        kind == 0 ? r0
                        : kind == 1 ? r1
                        : r2
                    ) != 0
                )
                    foreach (ulong placement in placements[kind])
                        if ((placement & unknown) == placement)
                            support |= placement;
            return (unknown & support)
                | ((ulong)(uint)r0 << 45)
                | ((ulong)(uint)r1 << 51)
                | ((ulong)(uint)r2 << 57);
        }

        private int Slot(ulong key)
        {
            ulong hash = key;
            hash = unchecked((hash ^ (hash >> 33)) * 0xff51afd7ed558ccdUL);
            hash = unchecked((hash ^ (hash >> 33)) * 0xc4ceb9fe1a85ec53UL);
            return (int)((hash ^ (hash >> 33)) & (uint)(cache.Length - 1));
        }

        private bool TryGet(ulong key, out T cost)
        {
            ref BoundedCacheEntry<T> entry = ref cache[Slot(key)];
            if (entry.Key != 0 && entry.Key == key)
            {
                hits++;
                cost = entry.Cost;
                return true;
            }
            cost = T.Zero;
            return false;
        }

        private void Store(ulong key, T cost)
        {
            ref BoundedCacheEntry<T> entry = ref cache[Slot(key)];
            if (entry.Key != 0 && entry.Key != key)
                replacements++;
            entry = new() { Key = key, Cost = cost };
        }

        private T Cost(PublicState state, ulong raw)
        {
            token.ThrowIfCancellationRequested();
            T cost;
            if (state.RemainingCount == 1)
            {
                cost = T.CreateChecked(SingleItemPolicy.OriginalCost(state, token));
                Store(raw, cost);
                return cost;
            }
            ExactAnalysis analysis = counter.Analyze(state);
            analyses++;
            ulong canonical = raw & (~Cells.All | analysis.W);
            bool normalized = canonical != raw;
            if (!normalized || !TryGet(canonical, out cost))
            {
                int cell = -1;
                foreach (int candidate in Cells.Indices(analysis.G))
                    if (cell < 0 || analysis.Hits[candidate] > analysis.Hits[cell])
                        cell = candidate;
                if (cell < 0)
                    ThrowHelper.ThrowIfInvalidOperation(
                        "Nonterminal continuation has empty support."
                    );
                cost = ActionCost(state, analysis, cell);
                if (normalized)
                    Store(canonical, cost);
            }
            Store(raw, cost);
            return cost;
        }

        private T ChildCost(PublicState state, int cell, Placement? item)
        {
            token.ThrowIfCancellationRequested();
            int r0 = state.Remaining[0],
                r1 = state.Remaining[1],
                r2 = state.Remaining[2];
            ulong unknown = state.Unknown & ~(1UL << cell);
            if (item is { } placement)
            {
                unknown &= ~placement.Mask;
                if (placement.Kind == 0)
                    r0--;
                else if (placement.Kind == 1)
                    r1--;
                else
                    r2--;
            }
            if (r0 + r1 + r2 == 0)
                return T.Zero;
            ulong key = LocalKey(unknown, r0, r1, r2);
            if (TryGet(key, out T cost))
                return cost;
            return Cost(state.Observe(cell, item).RecoverAll(), key);
        }

        private T ActionCost(PublicState state, ExactAnalysis analysis, int cell)
        {
            T misses = T.CreateChecked(checked(analysis.Total - analysis.Hits[cell]));
            T cost = misses;
            if (misses > T.Zero)
                cost = checked(cost + ChildCost(state, cell, null));
            foreach (CandidateMass candidate in analysis.Candidates)
            {
                token.ThrowIfCancellationRequested();
                if ((candidate.Placement.Mask & (1UL << cell)) != 0)
                    cost = checked(cost + ChildCost(state, cell, candidate.Placement));
            }
            return cost;
        }
    }

    private readonly record struct Key(ulong Unknown, int R0, int R1, int R2)
    {
        public static Key From(PublicState state, ulong unknown) =>
            new(unknown, state.Remaining[0], state.Remaining[1], state.Remaining[2]);
    }

    private sealed class Node(Key key, PublicState state, int id)
    {
        public Key Key = key;
        public PublicState? State = state;
        public int Canonical = id;
        public int Rank;
        public int EdgeStart,
            EdgeCount;
        public UInt128 MissMass,
            Cost;
    }

    private sealed class RootAction(int cell)
    {
        public readonly int Cell = cell;
        public int EdgeStart,
            EdgeCount;
        public UInt128 MissMass;
    }

    private sealed record Batch(int[] Ids, PublicState[] States);

    private sealed class Work(
        PublicState root,
        ExactAnalysis parent,
        int[] top,
        int? graphNodeThreshold,
        int? graphEdgeThreshold,
        long? graphBytesThreshold
    )
    {
        private readonly List<Node> nodes = [];
        private readonly List<int> edges = [];
        private readonly Dictionary<Key, int> raw = [];
        private readonly Dictionary<Key, int> normalized = [];
        private readonly ulong[][] localPlacements = CreatePlacements(root.Preset);
        private readonly List<int>[] pending = CreateRanks();
        private readonly List<int>[] ranks = CreateRanks();
        private readonly int[] positions = new int[Cells.Count + 1];
        private readonly RootAction[] roots = new RootAction[top.Length];
        private int analysisCount;
        private int reductionRank = 1,
            reductionPosition;

        // Fixed envelope includes 512 transient analysis packets and their borrowed state references.
        private const long FixedBytes = 64L * 1024 * 1024;
        private const int NodeBytes = 512;

        // A representative and its arrays fit within 1 KiB on the 45-cell board; shared arrays stay charged to children.
        private const int StateBytes = 1024;
        private long estimatedBytes = FixedBytes;
        private long peakEstimatedBytes = FixedBytes;
        private int liveStates;
        private int peakLiveStates;

        private static List<int>[] CreateRanks()
        {
            var result = new List<int>[Cells.Count + 1];
            for (int i = 0; i < result.Length; i++)
                result[i] = [];
            return result;
        }

        private static ulong[][] CreatePlacements(Preset preset)
        {
            var result = new ulong[3][];
            for (int kind = 0; kind < result.Length; kind++)
                result[kind] = Cells.Placements(
                    preset.Kinds[kind].Height,
                    preset.Kinds[kind].Width
                );
            return result;
        }

        private void Reserve(long bytes)
        {
            if (graphBytesThreshold is { } limit && bytes > limit - estimatedBytes)
                throw new ContinuationResourceLimitException(
                    ContinuationResource.Bytes,
                    limit,
                    checked(estimatedBytes + bytes),
                    estimatedBytes,
                    nodes.Count,
                    edges.Count
                );
            estimatedBytes = checked(estimatedBytes + bytes);
            peakEstimatedBytes = Math.Max(peakEstimatedBytes, estimatedBytes);
        }

        public void Initialize(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (
                root.RemainingCount == 0
                || root.KnownUnopened != 0
                || parent.Total == 0
                || parent.Hits.Length != Cells.Count
                || parent.G == 0
                || (parent.G & ~root.Unknown) != 0
            )
                throw new ArgumentException(
                    "Continuation requires an unfinished, fully recovered root and its exact analysis."
                );
            _ = checked(45 * parent.Total);
            Array.Sort(top);
            int expected = 0;
            UInt128 maximum = 0;
            foreach (int cell in Cells.Indices(parent.G))
                if (parent.Hits[cell] > maximum)
                    maximum = parent.Hits[cell];
            foreach (int cell in Cells.Indices(parent.G))
                if (parent.Hits[cell] == maximum)
                {
                    if (expected >= top.Length || top[expected++] != cell)
                        throw new ArgumentException(
                            "Every maximum-hit root action must be supplied exactly once."
                        );
                }
            if (expected != top.Length || expected == 0)
                throw new ArgumentException("Invalid maximum-hit root actions.");
            Reserve(0);
            for (int i = 0; i < top.Length; i++)
            {
                var action = new RootAction(top[i])
                {
                    EdgeStart = edges.Count,
                    MissMass = checked(parent.Total - parent.Hits[top[i]]),
                };
                Expand(
                    root,
                    Key.From(root, root.Unknown & parent.W),
                    parent,
                    top[i],
                    action.MissMass,
                    token
                );
                action.EdgeCount = edges.Count - action.EdgeStart;
                roots[i] = action;
            }
        }

        private int Intern(PublicState state, ulong unknown, int cell, Placement? item)
        {
            bool discovery = state.ValidateObservation(cell, item);
            int r0 = state.Remaining[0],
                r1 = state.Remaining[1],
                r2 = state.Remaining[2];
            if (discovery)
            {
                if (item!.Value.Kind == 0)
                    r0--;
                else if (item.Value.Kind == 1)
                    r1--;
                else
                    r2--;
            }
            if (r0 + r1 + r2 == 0)
                return -1;
            // Remove geometrically impossible cells before provisional interning; exact W remains authoritative after analysis.
            ulong support = 0;
            for (int kind = 0; kind < 3; kind++)
            {
                if (
                    (
                        kind == 0 ? r0
                        : kind == 1 ? r1
                        : r2
                    ) == 0
                )
                    continue;
                foreach (ulong placement in localPlacements[kind])
                    if ((placement & unknown) == placement)
                        support |= placement;
            }
            unknown &= support;
            if (unknown == 0)
                ThrowHelper.ThrowIfInvalidOperation(
                    "Nonterminal continuation has no possible local placement."
                );
            Key key = new(unknown, r0, r1, r2);
            if (normalized.TryGetValue(key, out int id))
                return id;
            if (raw.TryGetValue(key, out id))
                return id;
            if (graphNodeThreshold is { } nodeLimit && nodes.Count == nodeLimit)
                throw new ContinuationResourceLimitException(
                    ContinuationResource.Nodes,
                    nodeLimit,
                    (long)nodes.Count + 1,
                    estimatedBytes,
                    nodes.Count,
                    edges.Count
                );
            // Permanent node, dictionaries and list spare capacity outlive the representative state.
            Reserve(NodeBytes + StateBytes);
            id = nodes.Count;
            nodes.Add(new(key, state.ObserveValidated(cell, item, discovery, recover: true), id));
            peakLiveStates = Math.Max(peakLiveStates, ++liveStates);
            raw.Add(key, id);
            pending[BitOperations.PopCount(unknown)].Add(id);
            return id;
        }

        private void Edge(PublicState state, ulong unknown, int cell, Placement? item)
        {
            if (graphEdgeThreshold is { } edgeLimit && edges.Count == edgeLimit)
                throw new ContinuationResourceLimitException(
                    ContinuationResource.Edges,
                    edgeLimit,
                    (long)edges.Count + 1,
                    estimatedBytes,
                    nodes.Count,
                    edges.Count
                );
            Reserve(32);
            edges.Add(Intern(state, unknown, cell, item));
        }

        private void Expand(
            PublicState state,
            Key key,
            ExactAnalysis analysis,
            int cell,
            UInt128 missMass,
            CancellationToken token
        )
        {
            ulong bit = 1UL << cell;
            if (missMass > 0)
                Edge(state, key.Unknown & ~bit, cell, null);
            foreach (CandidateMass candidate in analysis.Candidates)
            {
                token.ThrowIfCancellationRequested();
                if ((candidate.Placement.Mask & bit) != 0)
                    Edge(state, key.Unknown & ~candidate.Placement.Mask, cell, candidate.Placement);
            }
        }

        public Batch[] TakeNextBatches(CancellationToken token)
        {
            for (int rank = Cells.Count; rank > 0; rank--)
            {
                token.ThrowIfCancellationRequested();
                if (positions[rank] == pending[rank].Count)
                    continue;
                Batch[] batches = TakeBatches(rank, token);
                if (batches.Length != 0)
                    return batches;
            }
            return [];
        }

        private Batch[] TakeBatches(int rank, CancellationToken token)
        {
            var batches = new List<Batch>(SliceWindow);
            var bucket = pending[rank];
            while (positions[rank] < bucket.Count && batches.Count < SliceWindow)
            {
                var ids = new List<int>(SliceSize);
                var states = new List<PublicState>(SliceSize);
                while (positions[rank] < bucket.Count && ids.Count < SliceSize)
                {
                    token.ThrowIfCancellationRequested();
                    int id = bucket[positions[rank]++];
                    Node node = nodes[id];
                    if (node.Canonical != id || node.State is null)
                        continue;
                    ids.Add(id);
                    states.Add(node.State);
                }
                if (ids.Count > 0)
                    batches.Add(new(ids.ToArray(), states.ToArray()));
            }
            return batches.ToArray();
        }

        public void InstallAndExpand(Batch batch, ExactAnalysis[] packets, CancellationToken token)
        {
            for (int i = 0; i < batch.Ids.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                analysisCount++;
                int id = batch.Ids[i];
                Node node = nodes[id];
                if (node.Canonical != id)
                    continue;
                ExactAnalysis analysis = packets[i];
                Key key = node.Key with { Unknown = node.Key.Unknown & analysis.W };
                if (key.Unknown == 0 || analysis.G == 0)
                    ThrowHelper.ThrowIfInvalidOperation(
                        "Nonterminal continuation has empty support."
                    );
                if (normalized.TryGetValue(key, out int existing))
                {
                    node.Canonical = existing;
                    ReleaseState(node);
                    continue;
                }
                normalized.Add(key, id);
                if (
                    raw.TryGetValue(key, out int equivalent)
                    && equivalent != id
                    && nodes[equivalent].State is not null
                )
                {
                    nodes[equivalent].Canonical = id;
                    ReleaseState(nodes[equivalent]);
                }
                node.Key = key;
                node.Rank = BitOperations.PopCount(key.Unknown);
                ranks[node.Rank].Add(id);
                int cell = -1;
                foreach (int candidate in Cells.Indices(analysis.G))
                    if (cell < 0 || analysis.Hits[candidate] > analysis.Hits[cell])
                        cell = candidate;
                node.MissMass = checked(analysis.Total - analysis.Hits[cell]);
                node.EdgeStart = edges.Count;
                Expand(batch.States[i], key, analysis, cell, node.MissMass, token);
                node.EdgeCount = edges.Count - node.EdgeStart;
                ReleaseState(node);
            }
        }

        private void ReleaseState(Node node)
        {
            if (node.State is null)
                return;
            node.State = null;
            liveStates--;
            estimatedBytes -= StateBytes;
        }

        public int[][] TakeNextReductionSlices(CancellationToken token)
        {
            while (reductionRank <= Cells.Count)
            {
                token.ThrowIfCancellationRequested();
                if (reductionPosition == ranks[reductionRank].Count)
                {
                    reductionRank++;
                    reductionPosition = 0;
                    continue;
                }
                int[][] slices = ReductionSlices(reductionRank, reductionPosition, token);
                foreach (int[] slice in slices)
                    reductionPosition += slice.Length;
                return slices;
            }
            return [];
        }

        private int[][] ReductionSlices(int rank, int start, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var bucket = ranks[rank];
            int count = Math.Min(SliceWindow, (bucket.Count - start + SliceSize - 1) / SliceSize);
            var result = new int[count][];
            for (int i = 0; i < count; i++)
            {
                int offset = start + i * SliceSize;
                int length = Math.Min(SliceSize, bucket.Count - offset);
                var ids = new int[length];
                bucket.CopyTo(offset, ids, 0, length);
                result[i] = ids;
            }
            return result;
        }

        private UInt128 Sum(int start, int count, int parentRank, CancellationToken token)
        {
            UInt128 cost = 0;
            for (int edge = start; edge < start + count; edge++)
            {
                token.ThrowIfCancellationRequested();
                int id = edges[edge];
                if (id < 0)
                    continue;
                while (nodes[id].Canonical != id)
                    id = nodes[id].Canonical;
                Node child = nodes[id];
                if (child.Rank >= parentRank || child.Rank == 0)
                    ThrowHelper.ThrowIfInvalidOperation(
                        "Continuation edge must strictly decrease normalized rank."
                    );
                cost = checked(cost + child.Cost);
            }
            return cost;
        }

        public void Reduce(int[] ids, CancellationToken token)
        {
            foreach (int id in ids)
            {
                Node node = nodes[id];
                node.Cost = checked(
                    node.MissMass + Sum(node.EdgeStart, node.EdgeCount, node.Rank, token)
                );
            }
        }

        public ContinuationResult Result(CancellationToken token)
        {
            var choices = new ContinuationChoice[roots.Length];
            for (int i = 0; i < roots.Length; i++)
            {
                RootAction action = roots[i];
                choices[i] = new(
                    action.Cell,
                    checked(
                        action.MissMass
                        + Sum(action.EdgeStart, action.EdgeCount, Cells.Count + 1, token)
                    )
                );
            }
            return new(
                choices,
                normalized.Count,
                edges.Count,
                analysisCount,
                nodes.Count,
                peakEstimatedBytes,
                estimatedBytes,
                peakLiveStates
            );
        }
    }
}
