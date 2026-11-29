namespace SchaleImRunner.Execution;

public readonly record struct RunResourceSnapshot(
    int MaxContinuationRoots,
    long ReservedBytes,
    long PeakReservedBytes,
    int Waiting,
    int ActiveContinuationRoots,
    int PeakActiveContinuationRoots,
    long ContinuationAdmissions,
    TimeSpan ContinuationWaitTime,
    TimeSpan ContinuationHeldTime,
    TimeSpan MaxContinuationWaitTime
);

/// <summary>Passive ownership estimates and a continuation concurrency gate; no memory budget.</summary>
public sealed class RunResources : IDisposable
{
    public const long GiB = 1024L * 1024 * 1024;
    private readonly Lock gate = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim roots;
    private readonly int maxContinuationRoots;
    private readonly TimeProvider clock;
    private long continuationAdmissions;
    private TimeSpan continuationWaitTime,
        continuationHeldTime,
        maxContinuationWaitTime;
    private long reserved,
        peak;
    private int waiting,
        activeRoots,
        peakActiveRoots;
    private bool disposed;

    public RunResources(int maxContinuationRoots = 2, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxContinuationRoots);
        this.maxContinuationRoots = maxContinuationRoots;
        roots = new(maxContinuationRoots, maxContinuationRoots);
        clock = timeProvider ?? TimeProvider.System;
    }

    public RunResourceSnapshot Snapshot
    {
        get
        {
            lock (gate)
                return new(
                    maxContinuationRoots,
                    reserved,
                    peak,
                    waiting,
                    activeRoots,
                    peakActiveRoots,
                    continuationAdmissions,
                    continuationWaitTime,
                    continuationHeldTime,
                    maxContinuationWaitTime
                );
        }
    }

    public IDisposable Reserve(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            reserved = checked(reserved + bytes);
            peak = Math.Max(peak, reserved);
        }
        return new Reservation(() =>
        {
            lock (gate)
                reserved -= bytes;
        });
    }

    public Task<IDisposable> ReserveAsync(long bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Reserve(bytes));
    }

    public async Task<IDisposable> AcquireContinuationAsync(CancellationToken token = default)
    {
        long started = clock.GetTimestamp();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stopping.Token);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            waiting++;
        }
        try
        {
            await roots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
                waiting--;
        }
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            long admitted = clock.GetTimestamp();
            TimeSpan elapsed = clock.GetElapsedTime(started, admitted);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                activeRoots++;
                peakActiveRoots = Math.Max(peakActiveRoots, activeRoots);
                continuationAdmissions++;
                continuationWaitTime += elapsed;
                if (elapsed > maxContinuationWaitTime)
                    maxContinuationWaitTime = elapsed;
            }
            return new Reservation(() =>
            {
                try
                {
                    lock (gate)
                    {
                        activeRoots--;
                        continuationHeldTime += clock.GetElapsedTime(admitted);
                    }
                }
                finally
                {
                    roots.Release();
                }
            });
        }
        catch
        {
            roots.Release();
            throw;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
        }
        stopping.Cancel();
        // Outstanding tickets can still return slots; waiting operations observe cancellation.
    }

    private sealed class Reservation(Action release) : IDisposable
    {
        private Action? callback = release;

        public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke();
    }
}
