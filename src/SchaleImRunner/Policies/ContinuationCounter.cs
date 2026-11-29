using System.Numerics;
using System.Runtime.CompilerServices;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

internal interface IContinuationCounter
{
    long WorkspaceFallbacks { get; }
    int CacheCapacity { get; }
    long CacheBytes { get; }
    long CacheHits { get; }
    long CacheReplacements { get; }
    long EstimatedBytes { get; }
    ExactAnalysis Analyze(PublicState state);
}

internal sealed class ContinuationCounter
{
    private readonly IContinuationCounter implementation;

    internal static int EntryBytes(Preset preset) =>
        FitsUInt64(preset)
            ? ContinuationCounter<ulong>.CacheEntryBytes
            : ContinuationCounter<UInt128>.CacheEntryBytes;

    internal long WorkspaceFallbacks => implementation.WorkspaceFallbacks;
    internal int CacheCapacity => implementation.CacheCapacity;
    internal long CacheBytes => implementation.CacheBytes;
    internal long CacheHits => implementation.CacheHits;
    internal long CacheReplacements => implementation.CacheReplacements;
    internal long EstimatedBytes => implementation.EstimatedBytes;
    internal bool UsesUInt64 { get; }

    internal ContinuationCounter(
        Preset preset,
        long maxCacheBytes,
        int maxPrefixNodes = 65536,
        Func<PublicState, ExactAnalysis>? fallback = null,
        CancellationToken token = default
    )
    {
        ArgumentNullException.ThrowIfNull(preset);
        token.ThrowIfCancellationRequested();
        UsesUInt64 = FitsUInt64(preset);
        implementation = UsesUInt64
            ? new ContinuationCounter<ulong>(preset, maxCacheBytes, maxPrefixNodes, fallback, token)
            : new ContinuationCounter<UInt128>(
                preset,
                maxCacheBytes,
                maxPrefixNodes,
                fallback,
                token
            );
    }

    internal ExactAnalysis Analyze(PublicState state) => implementation.Analyze(state);

    internal static bool FitsUInt64(Preset preset, uint maxPerWorld = 1)
    {
        UInt128 limit = ulong.MaxValue / maxPerWorld;
        UInt128 bound = 1;
        for (int kind = 0; kind < 3; kind++)
        {
            var shape = preset.Kinds[kind];
            int placements = Orientations(shape.Height, shape.Width);
            if (shape.Height != shape.Width)
                placements += Orientations(shape.Width, shape.Height);
            // Ignore overlap, and maximize over all lower remaining counts as well.
            int count = Math.Min(preset.Kinds[kind].Count, placements / 2);
            UInt128 combinations = 1;
            for (int i = 1; i <= count; i++)
                combinations = checked(combinations * (uint)(placements - i + 1)) / (uint)i;
            if (combinations > limit || bound > limit / combinations)
                return false;
            bound *= combinations;
        }
        return true;

        static int Orientations(int height, int width) =>
            height <= Cells.Rows && width <= Cells.Columns
                ? (Cells.Rows - height + 1) * (Cells.Columns - width + 1)
                : 0;
    }
}

internal sealed class ContinuationCounter<T> : IContinuationCounter
    where T : unmanaged, IBinaryInteger<T>
{
    private struct CacheEntry
    {
        internal ulong Key;
        internal T Count;
    }

    private readonly GeometryCatalog geometry;
    private readonly CacheEntry[] cache;
    private readonly CancellationToken token;
    private readonly int area0,
        area1,
        area2;
    private readonly ulong[] prefixKeys;
    private readonly T[] prefixWays;
    private readonly int[] prefixNext;
    private readonly Dictionary<ulong, int> prefixIds = [];
    private readonly Func<PublicState, ExactAnalysis>? fallback;
    public long WorkspaceFallbacks { get; private set; }
    internal static int CacheEntryBytes => Unsafe.SizeOf<CacheEntry>();
    public int CacheCapacity => cache.Length;
    public long CacheBytes => (long)cache.Length * CacheEntryBytes;
    public long CacheHits { get; private set; }
    public long CacheReplacements { get; private set; }
    public long EstimatedBytes => 16L * 1024 * 1024 + CacheBytes;

    internal ContinuationCounter(
        Preset preset,
        long maxCacheBytes,
        int maxPrefixNodes = 65536,
        Func<PublicState, ExactAnalysis>? fallback = null,
        CancellationToken token = default
    )
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCacheBytes, CacheEntryBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPrefixNodes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPrefixNodes, 65536);
        this.token = token;
        token.ThrowIfCancellationRequested();
        geometry = GeometryCatalog.Shared(preset);
        area0 = Area(preset.Kinds[0]);
        area1 = Area(preset.Kinds[1]);
        area2 = Area(preset.Kinds[2]);
        int slots = 1;
        while (slots < 32 * 1024 * 1024 && slots * 2L <= maxCacheBytes / CacheEntryBytes)
            slots *= 2;
        cache = new CacheEntry[slots];
        prefixKeys = new ulong[maxPrefixNodes];
        prefixWays = new T[maxPrefixNodes];
        prefixNext = new int[maxPrefixNodes];
        this.fallback = fallback;
    }

    private static int Area(ItemKind kind) => kind.Count == 0 ? 0 : kind.Height * kind.Width;

    private T Count(ulong free, int counts)
    {
        token.ThrowIfCancellationRequested();
        if (counts == 0)
            return T.One;
        int area =
            (counts & 63) * area0 + ((counts >> 6) & 63) * area1 + ((counts >> 12) & 63) * area2;
        int freeCount = BitOperations.PopCount(free);
        if (area > freeCount)
            return T.Zero;
        ulong key = free | ((ulong)(uint)counts << Cells.Count);
        ulong hash = unchecked((key ^ (key >> 33)) * 0xff51afd7ed558ccdUL);
        hash = unchecked((hash ^ (hash >> 33)) * 0xc4ceb9fe1a85ec53UL);
        int slot = (int)((hash ^ (hash >> 33)) & (uint)(cache.Length - 1));
        if (cache[slot].Key == key)
        {
            CacheHits++;
            return cache[slot].Count;
        }
        int position = BitOperations.TrailingZeroCount(free);
        T total = area < freeCount ? Count(free & ~(1UL << position), counts) : T.Zero;
        foreach (int id in geometry.AtAnchor(position))
        {
            Placement placement = geometry.Placements[id];
            ulong mask = geometry.ScanMasks[id];
            if (((counts >> (placement.Kind * 6)) & 63) != 0 && (mask & free) == mask)
                total = checked(total + Count(free & ~mask, counts - (1 << (placement.Kind * 6))));
        }
        if (cache[slot].Key != 0 && cache[slot].Key != key)
            CacheReplacements++;
        cache[slot] = new() { Key = key, Count = total };
        return total;
    }

    public ExactAnalysis Analyze(PublicState state)
    {
        try
        {
            return AnalyzeCore(state);
        }
        catch (PrefixCapacityException) when (fallback is not null)
        {
            WorkspaceFallbacks++;
            return fallback(state);
        }
        finally
        {
            int used = prefixIds.Count;
            int capacity = prefixIds.EnsureCapacity(0);
            prefixIds.Clear();
            if (capacity >= 4096 && used < capacity / 8)
                prefixIds.TrimExcess();
        }
    }

    private sealed class PrefixCapacityException : Exception;

    private void AddPrefix(ulong free, int counts, T ways, Span<int> heads)
    {
        if (counts == 0)
            return;
        ulong key = free | ((ulong)(uint)counts << Cells.Count);
        if (prefixIds.TryGetValue(key, out int id))
        {
            prefixWays[id] = checked(prefixWays[id] + ways);
            return;
        }
        id = prefixIds.Count;
        if (id == prefixKeys.Length)
            throw new PrefixCapacityException();
        prefixIds.Add(key, id);
        prefixKeys[id] = key;
        prefixWays[id] = ways;
        int position = BitOperations.TrailingZeroCount(free);
        prefixNext[id] = heads[position];
        heads[position] = id;
    }

    private ExactAnalysis AnalyzeCore(PublicState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        token.ThrowIfCancellationRequested();
        if (!geometry.Preset.ValueEquals(state.Preset))
            throw new ArgumentException(
                "Continuation counter requires its original preset.",
                nameof(state)
            );
        ulong free = GeometryCatalog.ToScan(state.Unknown);
        int counts = state.Remaining[0] | state.Remaining[1] << 6 | state.Remaining[2] << 12;
        T total = Count(free, counts);
        if (total == T.Zero)
            ThrowHelper.ThrowIfInvalidOperation(
                "Public state has no consistent completed placement."
            );
        Span<T> masses = stackalloc T[geometry.Placements.Length];
        masses.Clear();
        Span<int> heads = stackalloc int[Cells.Count];
        heads.Fill(-1);
        AddPrefix(free, counts, T.One, heads);
        for (int position = 0; position < Cells.Count; position++)
        for (int node = heads[position]; node >= 0; node = prefixNext[node])
        {
            token.ThrowIfCancellationRequested();
            ulong nodeFree = prefixKeys[node] & Cells.All;
            int nodeCounts = (int)(prefixKeys[node] >> Cells.Count);
            T ways = prefixWays[node];
            ulong emptyFree = nodeFree & ~(1UL << position);
            if (Count(emptyFree, nodeCounts) != T.Zero)
                AddPrefix(emptyFree, nodeCounts, ways, heads);
            foreach (int id in geometry.AtAnchor(position))
            {
                Placement placement = geometry.Placements[id];
                ulong mask = geometry.ScanMasks[id];
                if (((nodeCounts >> (placement.Kind * 6)) & 63) == 0 || (mask & nodeFree) != mask)
                    continue;
                ulong childFree = nodeFree & ~mask;
                int childCounts = nodeCounts - (1 << (placement.Kind * 6));
                T suffix = Count(childFree, childCounts);
                if (suffix == T.Zero)
                    continue;
                masses[id] = checked(masses[id] + checked(ways * suffix));
                AddPrefix(childFree, childCounts, ways, heads);
            }
        }
        int candidateCount = 0;
        foreach (T mass in masses)
            if (mass != T.Zero)
                candidateCount++;
        var candidates = new CandidateMass[candidateCount];
        int candidateIndex = 0;
        Span<T> hitMasses = stackalloc T[Cells.Count];
        hitMasses.Clear();
        ulong w = 0;
        for (int id = 0; id < geometry.Placements.Length; id++)
        {
            Placement placement = geometry.Placements[id];
            T mass = masses[id];
            if (mass == T.Zero)
                continue;
            candidates[candidateIndex++] = new(placement, UInt128.CreateChecked(mass));
            w |= placement.Mask;
            foreach (int cell in Cells.Indices(placement.Mask))
                hitMasses[cell] = checked(hitMasses[cell] + mass);
        }
        var hits = new UInt128[Cells.Count];
        for (int cell = 0; cell < Cells.Count; cell++)
            hits[cell] = UInt128.CreateChecked(hitMasses[cell]);
        ulong g = w;
        if (state.RemainingCount == 1)
            foreach (int cell in Cells.Indices(w))
            foreach (int other in Cells.Indices(w & ~(1UL << cell)))
            {
                bool subset = true,
                    strict = false;
                foreach (CandidateMass candidate in candidates)
                {
                    bool a = (candidate.Placement.Mask & (1UL << cell)) != 0;
                    bool b = (candidate.Placement.Mask & (1UL << other)) != 0;
                    if (a && !b)
                    {
                        subset = false;
                        break;
                    }
                    strict |= b && !a;
                }
                if (subset && strict)
                {
                    g &= ~(1UL << cell);
                    break;
                }
            }
        return new(UInt128.CreateChecked(total), candidates, hits, w, g);
    }
}
