using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

internal readonly record struct ObservationNode(ulong Occupied, int Counts, byte Position)
{
    public int Get(int kind) => (Counts >> (kind * 6)) & 63;
}

internal struct ObservationMemo
{
    // Suffix counts are at most 4^45 = 2^90; support witnesses use at most 45 bits.
    private readonly ulong low;
    private readonly uint high;
    public readonly UInt128 Count => ((UInt128)high << 64) | low;
    public int Index;

    public ObservationMemo(UInt128 count)
    {
        low = unchecked((ulong)count);
        high = checked((uint)(count >> 64));
        Index = 0;
    }
}

public sealed class WorkerArena : IDisposable
{
    internal readonly Dictionary<ObservationNode, ObservationMemo> Memo = [];
    private readonly long? maxBytes;
    private int memoCapacity;
    private readonly float[][] floatScratch =
    [
        [],
        [],
        [],
    ];
    private readonly uint[][] uintScratch =
    [
        [],
        [],
        [],
    ];
    private readonly bool[] scratchUsed = new bool[6];
    private readonly GeometryCatalog?[] geometries = new GeometryCatalog?[16];
    private readonly bool[] geometryUsed = new bool[16];
    private int geometryCount;
    private int nextGeometry;
    private long scratchBytes;
    private long temporary;
    private bool active;
    private bool disposed;
    private long retryPeak;
    public int? MaxStates { get; }
    public long? MaxBytes => maxBytes;

    /// <summary>Highest logical reservation in the current or last job; not a process-memory measurement.</summary>
    public long PeakReservedBytes { get; private set; }
    public long ColdRetryCount { get; private set; }
    public long ActiveReservedBytes => active ? RetainedBytes + temporary : 0;
    public long RetainedBytes =>
        checked((long)memoCapacity * 112 + scratchBytes + (long)geometryCount * 65536);

    public WorkerArena(long? maxBytes = null, int? maxStates = null)
    {
        ThrowHelper.ThrowIfNegativeOrZero(maxBytes);
        ThrowHelper.ThrowIfNegativeOrZero(maxStates);
        this.maxBytes = maxBytes;
        MaxStates = maxStates;
    }

    internal void Begin()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (active)
            ThrowHelper.ThrowIfInvalidOperation("Worker arena is already in use.");
        active = true;
        PeakReservedBytes = Math.Max(RetainedBytes, retryPeak);
        retryPeak = 0;
    }

    internal GeometryCatalog Geometry(Preset preset)
    {
        for (int i = 0; i < geometries.Length; i++)
        {
            var cached = geometries[i];
            if (cached is null)
                continue;
            bool matches = true;
            for (int kind = 0; kind < 3; kind++)
                matches &=
                    cached.Preset.Kinds[kind].Height == preset.Kinds[kind].Height
                    && cached.Preset.Kinds[kind].Width == preset.Kinds[kind].Width;
            if (matches)
            {
                geometryUsed[i] = true;
                return cached;
            }
        }
        // Geometry, anchor lists, construction copies, and cache slots together fit this fixed charge.
        Reserve(65536);
        var geometry = GeometryCatalog.Shared(preset);
        for (int n = 0; n < geometries.Length; n++)
        {
            int slot = nextGeometry;
            nextGeometry = (nextGeometry + 1) % geometries.Length;
            if (geometryUsed[slot])
                continue;
            if (geometries[slot] is null)
                geometryCount++;
            temporary -= 65536;
            geometries[slot] = geometry;
            geometryUsed[slot] = true;
            return geometry;
        }
        return geometry;
    }

    internal void Reserve(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (maxBytes.HasValue && bytes > maxBytes.Value - RetainedBytes - temporary)
        {
            // Only buffers not borrowed by this job can be evicted; numeric work and precision stay unchanged.
            for (int i = 0; i < 3; i++)
            {
                if (!scratchUsed[i] && floatScratch[i].Length != 0)
                {
                    scratchBytes -= (long)floatScratch[i].Length * 4 + 64;
                    floatScratch[i] = [];
                }
                if (!scratchUsed[i + 3] && uintScratch[i].Length != 0)
                {
                    scratchBytes -= (long)uintScratch[i].Length * 4 + 64;
                    uintScratch[i] = [];
                }
            }
            for (int i = 0; i < geometries.Length; i++)
                if (!geometryUsed[i] && geometries[i] is not null)
                {
                    geometries[i] = null;
                    geometryCount--;
                }
            // Live memo order is preserved; pure entry points may retry once after releasing the idle arena.
            if (
                maxBytes.HasValue
                && bytes > maxBytes.Value - RetainedBytes - temporary
                && Memo.Count == 0
                && memoCapacity != 0
            )
            {
                Memo.TrimExcess();
                memoCapacity = 0;
            }
        }
        if (maxBytes.HasValue && bytes > maxBytes.Value - RetainedBytes - temporary)
            throw new ObservationResourceLimitException();
        temporary = checked(temporary + bytes);
        PeakReservedBytes = Math.Max(PeakReservedBytes, checked(RetainedBytes + temporary));
    }

    internal void Add(ObservationNode node, UInt128 value)
    {
        if (Memo.Count == MaxStates)
            throw new ObservationResourceLimitException();
        if (Memo.Count == memoCapacity)
        {
            int target = (int)Math.Min(Array.MaxLength, Math.Max(16L, (long)memoCapacity * 2));
            if (MaxStates is int maximum)
                target = Math.Min(maximum, target);
            // Reserve old and new hash storage together before rehashing; 112 includes buckets and alignment.
            long bytes = checked((long)target * 224);
            Reserve(bytes);
            int capacity = Memo.EnsureCapacity(target);
            temporary -= bytes;
            memoCapacity = capacity;
            if (maxBytes.HasValue && checked(RetainedBytes + temporary) > maxBytes.Value)
                throw new ObservationResourceLimitException();
        }
        Memo.Add(node, new(value));
    }

    internal T[] Scratch<T>(int slot, int length)
        where T : unmanaged
    {
        int usedSlot = typeof(T) == typeof(float) ? slot : slot + 3;
        scratchUsed[usedSlot] = true;
        T[] previous =
            typeof(T) == typeof(float)
                ? (T[])(object)floatScratch[slot]
                : (T[])(object)uintScratch[slot];
        if (previous.Length < length)
        {
            long bytes = checked((long)length * 4 + 64);
            Reserve(bytes);
            var buffer = new T[length];
            scratchBytes = checked(
                scratchBytes + bytes - (previous.Length == 0 ? 0 : (long)previous.Length * 4 + 64)
            );
            temporary -= bytes;
            if (typeof(T) == typeof(float))
                floatScratch[slot] = (float[])(object)buffer;
            else
                uintScratch[slot] = (uint[])(object)buffer;
            return buffer;
        }
        previous.AsSpan(0, length).Clear();
        return previous;
    }

    internal long TemporaryBytes => temporary;

    internal void ReleaseTemporary(long checkpoint) => temporary = checkpoint;

    public void Reset()
    {
        // Dictionary.Clear zeros every bucket, so a large past job must not tax millions of tiny jobs.
        bool shrinkMemo = active && memoCapacity >= 4096 && Memo.Count < memoCapacity / 8;
        Memo.Clear();
        if (shrinkMemo)
        {
            Memo.TrimExcess();
            memoCapacity = Memo.EnsureCapacity(0);
        }
        Array.Clear(scratchUsed);
        Array.Clear(geometryUsed);
        temporary = 0;
        active = false;
    }

    internal void PrepareColdRetry()
    {
        long peak = PeakReservedBytes;
        TrimIdle();
        retryPeak = peak;
        ColdRetryCount++;
    }

    public void TrimIdle()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (active)
            ThrowHelper.ThrowIfInvalidOperation("Cannot trim a borrowed worker arena.");
        Memo.Clear();
        Memo.TrimExcess();
        memoCapacity = 0;
        for (int i = 0; i < 3; i++)
        {
            floatScratch[i] = [];
            uintScratch[i] = [];
        }
        Array.Clear(geometries);
        geometryCount = 0;
        scratchBytes = 0;
        retryPeak = 0;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        Reset();
        TrimIdle();
        disposed = true;
    }
}

public sealed class ObservationResourceLimitException()
    : Exception("Observation worker arena capacity exceeded.");
