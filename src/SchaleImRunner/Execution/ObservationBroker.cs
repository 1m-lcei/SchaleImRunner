using Microsoft.Extensions.Logging;
using SchaleImRunner.Cuda;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using ZLogger;

namespace SchaleImRunner.Execution;

public sealed record ObservationBrokerOptions
{
    public RunDevice Device { get; init; } = RunDevice.Cpu;
    public int Workers { get; init; } = 8;
    public int MaxPending { get; init; } = 128;
    public int MaxSubscribers { get; init; } = 1024;
    public long CacheBytes { get; init; } = 256L * 1024 * 1024;
    public long? WorkerBytes { get; init; }
    public int? MaxStates { get; init; }
    internal Func<
        RunResources,
        CpuScheduler,
        ILogger,
        TimeProvider,
        IObservationBackend
    >? CudaFactory { get; init; }
}

public readonly record struct ObservationBrokerSnapshot(
    int Pending,
    int ActiveWorkers,
    int OutstandingRequests,
    long Executions,
    long PendingJoins,
    long CacheHits,
    long CacheBytes,
    long LivePacketBytes,
    long ActiveReservedBytes
);

/// <summary>Owned logical capacities after shutdown; this does not claim the CLR heap has been collected.</summary>
public readonly record struct RunCleanupSnapshot(
    ObservationBrokerSnapshot Broker,
    CpuSchedulerSnapshot Cpu,
    CudaOwnerSnapshot? Cuda,
    RunResourceSnapshot Resources
)
{
    public int ActiveWorkers => Cpu.ActiveWorkers;
    public int Pending => Broker.Pending;
    public int OutstandingRequests => Broker.OutstandingRequests;
    public long LivePacketBytes => Broker.LivePacketBytes;
    public long ActiveReservedBytes => Cpu.ActiveReservedBytes;
    public long RetainedArenaBytes => Cpu.RetainedArenaBytes;
    public long CudaDeviceBytes => Cuda?.DeviceBytes ?? 0;
    public long CudaHostReservedBytes => Cuda?.HostReservedBytes ?? 0;
    public bool IsOwnerClear =>
        ActiveWorkers == 0
        && Pending == 0
        && OutstandingRequests == 0
        && LivePacketBytes == 0
        && ActiveReservedBytes == 0
        && RetainedArenaBytes == 0
        && Broker.CacheBytes == 0
        && CudaDeviceBytes == 0
        && CudaHostReservedBytes == 0
        && Resources.Waiting == 0
        && Resources.ActiveContinuationRoots == 0;
    public bool IsClear => IsOwnerClear && Resources.ReservedBytes == 0;
}

public sealed class ObservationLease : IDisposable
{
    private Action? release;
    private ObservationBundle? bundle;
    private ExactAnalysis? parent;

    internal ObservationLease(ExactAnalysis parent, ObservationBundle? bundle, Action release) =>
        (this.parent, this.bundle, this.release) = (parent, bundle, release);

    public ExactAnalysis Parent
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref release) is null, this);
            return Volatile.Read(ref parent)
                ?? throw new ObjectDisposedException(nameof(ObservationLease));
        }
    }

    public ObservationBundle Bundle
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref release) is null, this);
            return Volatile.Read(ref bundle)
                ?? ThrowHelper.ThrowIfInvalidOperation<ObservationBundle>(
                    "This lease contains only a parent posterior."
                );
        }
    }

    public void Dispose()
    {
        var callback = Interlocked.Exchange(ref release, null);
        Interlocked.Exchange(ref bundle, null);
        Interlocked.Exchange(ref parent, null);
        callback?.Invoke();
    }
}

public sealed class ObservationBroker : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly ObservationBrokerOptions options;
    private readonly IObservationKernel kernel;
    private readonly ILogger<ObservationBroker> logger;
    private readonly TimeProvider clock;
    private readonly IObservationBackend? cuda;
    public CpuScheduler Scheduler { get; }
    public RunResources Resources { get; }
    public RunCleanupSnapshot CleanupSnapshot =>
        new(
            Snapshot,
            Scheduler.Snapshot,
            cuda is CudaOwner owner ? owner.Snapshot : null,
            Resources.Snapshot
        );
    private readonly bool ownsResources;
    private readonly CancellationTokenSource lifetime = new();
    internal CancellationToken LifetimeToken => lifetime.Token;
    private readonly Dictionary<RequestKey, Job> pending = [];
    private readonly HashSet<Job> jobs = [];
    private readonly Dictionary<RequestKey, Packet> cache = [];
    private readonly LinkedList<Packet> lru = [];
    private TaskCompletionSource changed = NewSignal();
    private Exception? failure;
    private bool disposed;
    private int outstanding;
    private long executions,
        joins,
        hits,
        cachedBytes,
        liveBytes;

    public ObservationBroker(
        IObservationKernel kernel,
        ILogger<ObservationBroker> logger,
        TimeProvider timeProvider,
        ObservationBrokerOptions? options = null,
        RunResources? resources = null
    )
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!kernel.NumericProfile.SequenceEqual(ObservationBundle.NumericProfile))
            throw new ArgumentException(
                "The broker requires mixed-fma-v1 ObservationBundles.",
                nameof(kernel)
            );
        this.options = options ?? new();
        ThrowHelper.ThrowIfEnumIsUndefined(this.options.Device, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.Workers, nameof(options));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(this.options.Workers, 8, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.MaxPending, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            this.options.MaxSubscribers,
            nameof(options)
        );
        ArgumentOutOfRangeException.ThrowIfNegative(this.options.CacheBytes, nameof(options));
        ThrowHelper.ThrowIfNegativeOrZero(this.options.WorkerBytes, nameof(options));
        ThrowHelper.ThrowIfNegativeOrZero(this.options.MaxStates, nameof(options));
        this.kernel = kernel;
        this.logger = logger;
        clock = timeProvider;
        Resources = resources ?? new RunResources(timeProvider: timeProvider);
        ownsResources = resources is null;
        try
        {
            Scheduler = new(
                this.options.Workers,
                this.options.MaxPending,
                this.options.WorkerBytes,
                this.options.MaxStates
            );
            if (this.options.Device == RunDevice.Cuda && kernel is ObservationKernel)
                cuda =
                    this.options.CudaFactory?.Invoke(Resources, Scheduler, logger, clock)
                    ?? new CudaOwner(Resources, Scheduler, logger, clock);
        }
        catch
        {
            if (ownsResources)
                Resources.Dispose();
            throw;
        }
    }

    public ObservationBrokerSnapshot Snapshot
    {
        get
        {
            lock (gate)
            {
                long reserved = Scheduler.Snapshot.ActiveReservedBytes;
                return new(
                    jobs.Count,
                    Scheduler.Snapshot.ActiveWorkers,
                    outstanding,
                    executions,
                    joins,
                    hits,
                    cachedBytes,
                    liveBytes,
                    reserved
                );
            }
        }
    }

    public Task<ObservationLease> RequestAsync(
        PublicState state,
        CancellationToken cancellationToken = default
    ) => RequestAsync(state, false, cancellationToken);

    public Task<ObservationLease> RequestParentAsync(
        PublicState state,
        CancellationToken cancellationToken = default
    ) => RequestAsync(state, true, cancellationToken);

    private async Task<ObservationLease> RequestAsync(
        PublicState state,
        bool parentOnly,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        var key = new RequestKey(PosteriorKey.From(state), parentOnly);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task wait;
            Job? job = null;
            Subscriber? subscriber = null;
            bool dispatch = false;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (failure is not null)
                    throw new InvalidOperationException(
                        "Observation broker admission is faulted.",
                        failure
                    );
                if (outstanding < options.MaxSubscribers)
                {
                    if (cache.TryGetValue(key, out var packet))
                    {
                        hits++;
                        outstanding++;
                        lru.Remove(packet.Node!);
                        lru.AddLast(packet.Node!);
                        return Lease(packet);
                    }
                    if (pending.TryGetValue(key, out job))
                        joins++;
                    else if (jobs.Count < options.MaxPending)
                    {
                        job = new(key, state);
                        pending.Add(key, job);
                        jobs.Add(job);
                        dispatch = true;
                    }
                    if (job is not null)
                    {
                        subscriber = new();
                        job.Subscribers.Add(subscriber);
                        outstanding++;
                    }
                }
                wait = changed.Task;
            }
            if (dispatch)
                _ = DispatchAsync(job!);
            if (subscriber is not null)
                return await AwaitSubscriber(job!, subscriber, cancellationToken)
                    .ConfigureAwait(false);
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ObservationLease> AwaitSubscriber(
        Job job,
        Subscriber subscriber,
        CancellationToken token
    )
    {
        using var registration = token.Register(() => Cancel(job, subscriber, token));
        return await subscriber.Completion.Task.ConfigureAwait(false);
    }

    private void Cancel(Job job, Subscriber subscriber, CancellationToken token)
    {
        bool cancelJob = false;
        lock (gate)
        {
            if (!subscriber.Active)
                return;
            subscriber.Active = false;
            job.Subscribers.Remove(subscriber);
            outstanding--;
            subscriber.Completion.TrySetCanceled(token);
            if (job.Subscribers.Count == 0)
            {
                job.Abandoned = true;
                if (pending.TryGetValue(job.Key, out var current) && ReferenceEquals(current, job))
                    pending.Remove(job.Key);
                cancelJob = true;
            }
            Signal();
        }
        if (cancelJob)
            CancelJob(job);
    }

    private async Task DispatchAsync(Job job)
    {
        Job[] cancel = [];
        try
        {
            Packet? result = null;
            Exception? error = null;
            try
            {
                lock (gate)
                    executions++;
                if (!job.Key.ParentOnly && cuda is not null && CudaOwner.Supports(job.State))
                {
                    var gpu = await cuda.TryEvaluateAsync(job.State, job.Cancellation.Token)
                        .ConfigureAwait(false);
                    if (gpu is not null)
                    {
                        if (!gpu.Matches(job.State))
                            ThrowHelper.ThrowIfInvalidOperation(
                                "CUDA bundle does not match the request."
                            );
                        result = new Packet(job.Key, gpu.Parent, gpu);
                    }
                }
                result ??= await Scheduler
                    .RunAsync(
                        (arena, token) =>
                        {
                            long started = clock.GetTimestamp();
                            ExactAnalysis parent;
                            ObservationBundle? bundle = null;
                            if (job.Key.ParentOnly)
                                parent = ExactKernel.Analyze(job.State, arena, token);
                            else
                            {
                                bundle = kernel.Evaluate(job.State, arena, token);
                                if (!bundle.Matches(job.State))
                                    ThrowHelper.ThrowIfInvalidOperation(
                                        "Observation kernel returned a different posterior."
                                    );
                                parent = bundle.Parent;
                            }
                            double elapsedMilliseconds = clock
                                .GetElapsedTime(started)
                                .TotalMilliseconds;
                            logger.ZLogDebug(
                                $"Observation calculation completed: parentOnly={job.Key.ParentOnly}, elapsedMilliseconds={elapsedMilliseconds}"
                            );
                            return new Packet(job.Key, parent, bundle);
                        },
                        job.Cancellation.Token
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                error = exception;
            }
            var fatalError = error switch
            {
                InconsistentPublicStateException or ObservationResourceLimitException => null,
                OperationCanceledException when job.Cancellation.IsCancellationRequested => null,
                _ => error,
            };
            if (error is ObservationResourceLimitException)
                logger.ZLogWarning(error, $"Observation job reached its resource limit.");
            else if (fatalError is not null)
                logger.ZLogError(fatalError, $"Observation job failed.");
            lock (gate)
            {
                if (pending.TryGetValue(job.Key, out var current) && ReferenceEquals(current, job))
                    pending.Remove(job.Key);
                if (fatalError is not null)
                    cancel = Fault(fatalError);
                if (!job.Abandoned && failure is null && result is not null && error is null)
                {
                    liveBytes = checked(liveBytes + result.PayloadBytes);
                    if (result.PayloadBytes <= options.CacheBytes)
                    {
                        result.References++;
                        result.Node = lru.AddLast(result);
                        cache.Add(job.Key, result);
                        cachedBytes = checked(cachedBytes + result.PayloadBytes);
                        while (cachedBytes > options.CacheBytes)
                            Evict(lru.First!.Value);
                    }
                    foreach (var subscriber in job.Subscribers)
                    {
                        subscriber.Active = false;
                        subscriber.Completion.TrySetResult(Lease(result));
                    }
                }
                else
                {
                    foreach (var subscriber in job.Subscribers)
                    {
                        subscriber.Active = false;
                        outstanding--;
                        if (error is OperationCanceledException && failure is null)
                            subscriber.Completion.TrySetCanceled(job.Cancellation.Token);
                        else
                            subscriber.Completion.TrySetException(
                                failure
                                    ?? error
                                    ?? new ObjectDisposedException(nameof(ObservationBroker))
                            );
                    }
                }
                job.Subscribers.Clear();
                Signal();
            }
        }
        catch (Exception exception)
        {
            lock (gate)
                cancel = Fault(exception);
        }
        finally
        {
            lock (gate)
            {
                jobs.Remove(job);
                if (pending.TryGetValue(job.Key, out var current) && ReferenceEquals(current, job))
                    pending.Remove(job.Key);
                Signal();
            }
            foreach (var other in cancel)
                CancelJob(other);
            job.Dispose();
            job.Finished.TrySetResult();
        }
    }

    // gate is held; backend cancellation happens outside it.
    private Job[] Fault(Exception error)
    {
        failure ??= error;
        Job[] cancel = new Job[jobs.Count];
        jobs.CopyTo(cancel);
        foreach (var job in cancel)
        {
            job.Abandoned = true;
            foreach (var subscriber in job.Subscribers)
            {
                if (!subscriber.Active)
                    continue;
                subscriber.Active = false;
                outstanding--;
                subscriber.Completion.TrySetException(failure);
            }
            job.Subscribers.Clear();
        }
        pending.Clear();
        while (lru.First is not null)
            Evict(lru.First.Value);
        return cancel;
    }

    private ObservationLease Lease(Packet packet)
    {
        packet.References++;
        return new(
            packet.Parent,
            packet.Bundle,
            () =>
            {
                lock (gate)
                {
                    outstanding--;
                    Release(packet);
                    Signal();
                }
            }
        );
    }

    private void Evict(Packet packet)
    {
        cache.Remove(packet.Key);
        lru.Remove(packet.Node!);
        cachedBytes -= packet.PayloadBytes;
        Release(packet);
    }

    private void Release(Packet packet)
    {
        if (--packet.References == 0)
            liveBytes -= packet.PayloadBytes;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Signal()
    {
        var previous = changed;
        changed = NewSignal();
        previous.TrySetResult();
    }

    private static void CancelJob(Job job)
    {
        try
        {
            job.Cancellation.Cancel();
        }
        catch (ObjectDisposedException) { } // Completion won the cancellation race.
    }

    public async ValueTask DisposeAsync()
    {
        Job[] cancel;
        lock (gate)
        {
            disposed = true;
            cancel = Fault(new ObjectDisposedException(nameof(ObservationBroker)));

            Signal();
        }
        foreach (var job in cancel)
            CancelJob(job);
        lifetime.Cancel();
        if (ownsResources)
            Resources.Dispose();
        Exception? deviceError = null;
        try
        {
            if (cuda is not null)
                await cuda.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            deviceError = error;
        }
        Task schedulerStopped = Scheduler.DisposeAsync().AsTask();
        Task[] finished = new Task[cancel.Length];
        for (int i = 0; i < cancel.Length; i++)
            finished[i] = cancel[i].Finished.Task;
        await Task.WhenAll(finished).ConfigureAwait(false);
        await schedulerStopped.ConfigureAwait(false);
        if (deviceError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(deviceError).Throw();
    }

    private sealed class Job(RequestKey key, PublicState state) : IDisposable
    {
        internal readonly RequestKey Key = key;
        internal readonly PublicState State = state;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly List<Subscriber> Subscribers = [];
        internal readonly TaskCompletionSource Finished = NewSignal();
        internal bool Abandoned;

        public void Dispose() => Cancellation.Dispose();
    }

    private sealed class Subscriber
    {
        internal bool Active = true;
        internal readonly TaskCompletionSource<ObservationLease> Completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
    }

    private readonly record struct RequestKey(PosteriorKey Posterior, bool ParentOnly);

    private sealed class Packet(RequestKey key, ExactAnalysis parent, ObservationBundle? bundle)
    {
        internal readonly RequestKey Key = key;
        internal readonly ExactAnalysis Parent = parent;
        internal readonly ObservationBundle? Bundle = bundle;
        internal readonly long PayloadBytes =
            bundle?.PayloadBytes
            ?? checked(256L + parent.Candidates.Length * 48L + Cells.Count * 16L);
        internal int References;
        internal LinkedListNode<Packet>? Node;
    }
}
