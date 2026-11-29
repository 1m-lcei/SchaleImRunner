using System.Threading.Channels;
using SchaleImRunner.Inference;

namespace SchaleImRunner.Execution;

public readonly record struct CpuSchedulerSnapshot(
    int ActiveWorkers,
    int PeakWorkers,
    long CompletedSlices,
    long ActiveReservedBytes,
    long RetainedArenaBytes,
    long PeakArenaReservationBytes
);

/// <summary>One shared pool for synchronous numeric, expansion, and reduction slices.</summary>
public sealed class CpuScheduler : IAsyncDisposable
{
    private static readonly AsyncLocal<CpuScheduler?> current = new();
    private readonly Channel<IWork> queue;
    private readonly CancellationTokenSource shutdown = new();
    private readonly WorkerArena[] arenas;
    private readonly Task[] workers;
    private readonly Lock disposeGate = new();
    private Task? disposal;
    private int active,
        peak,
        disposed;
    private long completed;
    public int WorkerCount => workers.Length;

    public CpuScheduler(
        int workers = 8,
        int queueCapacity = 128,
        long? workerBytes = null,
        int? maxStates = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workers);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(workers, 8);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        ThrowHelper.ThrowIfNegativeOrZero(workerBytes);
        ThrowHelper.ThrowIfNegativeOrZero(maxStates);
        queue = Channel.CreateBounded<IWork>(
            new BoundedChannelOptions(queueCapacity)
            {
                SingleReader = workers == 1,
                AllowSynchronousContinuations = false,
            }
        );
        arenas = new WorkerArena[workers];
        this.workers = new Task[workers];
        for (int i = 0; i < workers; i++)
            arenas[i] = new(workerBytes, maxStates);
        for (int i = 0; i < workers; i++)
        {
            int index = i;
            this.workers[i] = Task.Run(() => Run(index));
        }
    }

    public CpuSchedulerSnapshot Snapshot
    {
        get
        {
            long reserved = 0,
                retained = 0,
                peakReservation = 0;
            foreach (var arena in arenas)
            {
                reserved += arena.ActiveReservedBytes;
                retained += arena.RetainedBytes;
                peakReservation = Math.Max(peakReservation, arena.PeakReservedBytes);
            }
            return new(
                Volatile.Read(ref active),
                Volatile.Read(ref peak),
                Interlocked.Read(ref completed),
                reserved,
                retained,
                peakReservation
            );
        }
    }

    public async Task<T> RunAsync<T>(
        Func<WorkerArena, CancellationToken, T> work,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(work);
        if (current.Value is not null)
            ThrowHelper.ThrowIfInvalidOperation(
                "A CPU slice must return before submitting dependent work."
            );
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var item = new Work<T>(work, cancellationToken);
        try
        {
            await queue.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(CpuScheduler));
        }
        return await item.Completion.Task.ConfigureAwait(false);
    }

    private async Task Run(int index)
    {
        var arena = arenas[index];
        try
        {
            while (true)
            {
                IWork item;
                try
                {
                    // Assign one item per waiter; readiness notifications wake competing readers for one slice.
                    item = await queue.Reader.ReadAsync().ConfigureAwait(false);
                }
                catch (ChannelClosedException)
                {
                    break;
                }
                int now = Interlocked.Increment(ref active);
                int observed;
                do
                {
                    observed = Volatile.Read(ref peak);
                } while (
                    now > observed
                    && Interlocked.CompareExchange(ref peak, now, observed) != observed
                );
                current.Value = this;
                try
                {
                    item.Execute(arena, shutdown.Token);
                }
                finally
                {
                    arena.Reset();
                    current.Value = null;
                    Interlocked.Decrement(ref active);
                    Interlocked.Increment(ref completed);
                }
                item.Publish();
            }
        }
        finally
        {
            arena.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (current.Value is not null)
            ThrowHelper.ThrowIfInvalidOperation("A CPU slice cannot dispose a scheduler.");
        lock (disposeGate)
        {
            return new(disposal ??= Stop());
        }
    }

    private async Task Stop()
    {
        Interlocked.Exchange(ref disposed, 1);
        queue.Writer.TryComplete();
        shutdown.Cancel();
        await Task.WhenAll(workers).ConfigureAwait(false);
        shutdown.Dispose();
    }

    private interface IWork
    {
        void Execute(WorkerArena arena, CancellationToken shutdown);
        void Publish();
    }

    private sealed class Work<T>(
        Func<WorkerArena, CancellationToken, T> body,
        CancellationToken token
    ) : IWork
    {
        internal readonly TaskCompletionSource<T> Completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private T value = default!;
        private Exception? error;
        private CancellationToken cancelled;
        private bool wasCancelled;

        public void Execute(WorkerArena arena, CancellationToken shutdown)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                token,
                shutdown
            );
            try
            {
                cancellation.Token.ThrowIfCancellationRequested();
                value = body(arena, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException exception) when (cancellation.IsCancellationRequested)
            {
                wasCancelled = true;
                cancelled = exception.CancellationToken;
            }
            catch (Exception exception)
            {
                error = exception;
            }
        }

        public void Publish()
        {
            if (wasCancelled)
                Completion.TrySetCanceled(cancelled);
            else if (error is not null)
                Completion.TrySetException(error);
            else
                Completion.TrySetResult(value);
        }
    }
}
