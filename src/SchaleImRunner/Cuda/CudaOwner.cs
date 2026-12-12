using System.Numerics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using ZLogger;

namespace SchaleImRunner.Cuda;

public readonly record struct CudaOwnerSnapshot(
    long Executions,
    long MixedExecutions,
    long CpuSelections,
    long Uploads,
    long Evictions,
    long CapacityRejections,
    long UnsupportedRequests,
    long UnavailableRequests,
    long DeviceBytes,
    long PeakDeviceBytes,
    int ResidentRoots,
    int CatalogBuilds,
    long HostReservedBytes,
    bool Faulted
);

internal interface ICudaOwnerDevice : IDisposable
{
    float[]? EvaluateMixed(CudaMixedGraph graph, long maxBytes, CancellationToken token) => null;
    long EstimateBytes(CudaGraph graph);
    IDisposable Upload(CudaGraph graph, long maxBytes);
    CudaExactValues Evaluate(
        IDisposable resident,
        ulong unknown,
        ulong epoch,
        CancellationToken token
    );
}

internal sealed record CudaRawResult(CudaGraph Graph, CudaExactValues Values, ulong Epoch);

/// <summary>One device context, stream and request at a time; graph compilation uses the shared CPU scheduler.</summary>
public sealed class CudaOwner : IObservationBackend
{
    // Conservative crossover for the measured CPU/RTX 5070 pair; not a universal GPU speed guarantee.
    internal const int MinimumGpuPositiveNodes = 100_000;
    private const long HostBytes = (512L + 64) << 20;
    private const long CompilerBytes = 1L << 30;
    private readonly Lock gate = new();
    private readonly RunResources resources;
    private readonly CpuScheduler scheduler;
    private readonly ILogger logger;
    private readonly TimeProvider clock;
    private readonly long deviceBudget;
    private readonly Func<ICudaOwnerDevice> createDevice;
    private readonly Func<CancellationToken, CudaGraphCatalog> compile;
    private readonly Action<Thread>? startThread;
    private readonly Channel<Job> queue = Channel.CreateBounded<Job>(
        new BoundedChannelOptions(64) { SingleReader = true, AllowSynchronousContinuations = false }
    );
    private readonly CancellationTokenSource shutdown = new();
    private readonly TaskCompletionSource<bool> ready = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource finished = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private Task<CudaGraphCatalog?>? catalogTask;
    private Task? disposal;
    private TaskCompletionSource? requestsDrained;
    private int activeRequests;
    private IDisposable? hostReservation;
    private Exception? failure;
    private bool started,
        disposed,
        initialCapacityRejected;
    private long mixedExecutions,
        cpuSelections,
        requestHostBytes;
    private long epoch,
        executions,
        uploads,
        evictions,
        capacityRejections,
        unsupported,
        unavailable,
        deviceBytes,
        peakDeviceBytes;
    private int residentRoots,
        catalogBuilds;

    public CudaOwner(
        RunResources resources,
        CpuScheduler scheduler,
        ILogger logger,
        TimeProvider timeProvider
    )
        : this(
            resources,
            scheduler,
            logger,
            timeProvider,
            4L << 30,
            static () => new NativeDevice(),
            static token => CudaGraphCatalog.CreateDefault(cancellationToken: token)
        ) { }

    internal CudaOwner(
        RunResources resources,
        CpuScheduler scheduler,
        ILogger logger,
        TimeProvider timeProvider,
        long deviceBytes,
        Func<ICudaOwnerDevice> createDevice,
        Func<CancellationToken, CudaGraphCatalog> compile,
        Action<Thread>? startThread = null
    )
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(deviceBytes);
        this.startThread = startThread;
        (
            this.resources,
            this.scheduler,
            this.logger,
            clock,
            deviceBudget,
            this.createDevice,
            this.compile
        ) = (resources, scheduler, logger, timeProvider, deviceBytes, createDevice, compile);
    }

    public static bool Supports(PublicState state) =>
        state.KnownUnopened == 0
        && state.RemainingCount > 2
        && BitOperations.PopCount(state.Unknown) >= 38
        && CudaGraphCatalog.Supports(state);

    public CudaOwnerSnapshot Snapshot =>
        new(
            Interlocked.Read(ref executions),
            Interlocked.Read(ref mixedExecutions),
            Interlocked.Read(ref cpuSelections),
            Interlocked.Read(ref uploads),
            Interlocked.Read(ref evictions),
            Interlocked.Read(ref capacityRejections),
            Interlocked.Read(ref unsupported),
            Interlocked.Read(ref unavailable),
            Interlocked.Read(ref deviceBytes),
            Interlocked.Read(ref peakDeviceBytes),
            Volatile.Read(ref residentRoots),
            Volatile.Read(ref catalogBuilds),
            (Volatile.Read(ref hostReservation) is null ? 0 : HostBytes)
                + Interlocked.Read(ref requestHostBytes),
            Volatile.Read(ref failure) is not null
        );

    public async Task<ObservationBundle?> TryEvaluateAsync(
        PublicState state,
        CancellationToken cancellationToken = default
    )
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (activeRequests++ == 0)
                requestsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                shutdown.Token
            );
            return await TryEvaluateCoreAsync(state, cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
                if (--activeRequests == 0)
                    requestsDrained!.TrySetResult();
        }
    }

    private async Task<ObservationBundle?> TryEvaluateCoreAsync(
        PublicState state,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (failure is not null)
                throw failure;
            if (!Supports(state))
            {
                unsupported++;
                return null;
            }
            if (ready.Task.IsCompletedSuccessfully && !ready.Task.Result)
            {
                CountUnavailable();
                return null;
            }
        }
        // Track the accelerator's host envelope without imposing a process-memory budget.
        IDisposable reservation = resources.Reserve(512L << 20);
        Interlocked.Add(ref requestHostBytes, 512L << 20);
        try
        {
            using (reservation)
            {
                var prepared = await scheduler
                    .RunAsync(
                        (arena, ct) =>
                            ObservationKernel.PrepareCuda(
                                state,
                                arena,
                                MinimumGpuPositiveNodes,
                                ct
                            ),
                        token
                    )
                    .ConfigureAwait(false);
                if (prepared is CudaPreparation.Cpu cpu)
                {
                    Interlocked.Increment(ref cpuSelections);
                    logger.ZLogDebug(
                        $"CUDA triage selected CPU: positiveNodes={prepared.Eligibility.PositiveNodes}, threshold={MinimumGpuPositiveNodes}, exact={prepared.Eligibility.IsExact}"
                    );
                    return cpu.Bundle;
                }
                return prepared switch
                {
                    CudaPreparation.Exact exact => await EvaluateAndBind(
                            state,
                            exact.Eligibility,
                            token
                        )
                        .ConfigureAwait(false),
                    CudaPreparation.Mixed mixed => await EvaluateMixedAsync(
                            state,
                            mixed.Graph,
                            token
                        )
                        .ConfigureAwait(false),
                    _ => ThrowHelper.ThrowIfInvalidOperation<ObservationBundle?>(
                        "Unknown CUDA preparation."
                    ),
                };
            }
        }
        finally
        {
            Interlocked.Add(ref requestHostBytes, -(512L << 20));
        }
    }

    private async Task<ObservationBundle?> EvaluateMixedAsync(
        PublicState state,
        CudaMixedGraph graph,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (failure is not null)
                throw failure;
            if (!Supports(state))
            {
                unsupported++;
                return null;
            }
            EnsureStarted();
        }
        if (!await WaitForDeviceAsync(token).ConfigureAwait(false))
            return null;
        if (graph.DeviceBytes > deviceBudget)
        {
            Interlocked.Increment(ref capacityRejections);
            return null;
        }
        var completion = new TaskCompletionSource<float[]?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var job = new Job(null!, 0, 0, token)
        {
            MixedDeviceBytes = graph.DeviceBytes,
            Mixed = (device, ct) =>
            {
                try
                {
                    float[]? rows;
                    long activeBytes = Interlocked.Add(ref deviceBytes, graph.DeviceBytes);
                    Interlocked.Exchange(
                        ref peakDeviceBytes,
                        Math.Max(peakDeviceBytes, activeBytes)
                    );
                    Interlocked.Increment(ref uploads);
                    try
                    {
                        rows = device.EvaluateMixed(graph, deviceBudget, ct);
                    }
                    finally
                    {
                        Interlocked.Add(ref deviceBytes, -graph.DeviceBytes);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (rows is not null)
                    {
                        Interlocked.Increment(ref executions);
                        Interlocked.Increment(ref mixedExecutions);
                    }
                    completion.TrySetResult(rows);
                }
                catch (CudaCapacityException)
                {
                    Interlocked.Increment(ref capacityRejections);
                    completion.TrySetResult(null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    completion.TrySetCanceled(ct);
                }
                catch (Exception error)
                {
                    SetFailure(error);
                    completion.TrySetException(error);
                }
            },
            MixedFailure = error =>
            {
                if (error is OperationCanceledException cancelled)
                    completion.TrySetCanceled(cancelled.CancellationToken);
                else
                    completion.TrySetException(error);
            },
        };
        try
        {
            await queue.Writer.WriteAsync(job, token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            lock (gate)
                throw failure ?? new ObjectDisposedException(nameof(CudaOwner));
        }
        // Await the owner even after cancellation, so graph reservations outlive device use.
        float[]? result = await completion.Task.ConfigureAwait(false);
        if (result is null)
            return null;
        return await scheduler
            .RunAsync(
                (_, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return ObservationKernel.BindMixed(graph, result);
                },
                token
            )
            .ConfigureAwait(false);
    }

    /// <summary>Explicit exact diagnostic request; policy routing must use TryEvaluateAsync's precision gate.</summary>
    public Task<ObservationBundle?> EvaluateExactAsync(
        PublicState state,
        CancellationToken cancellationToken = default
    ) => EvaluateAndBind(state, null, cancellationToken);

    private async Task<ObservationBundle?> EvaluateAndBind(
        PublicState state,
        ObservationEligibility? eligibility,
        CancellationToken token
    )
    {
        CudaRawResult? result = await EvaluateRawAsync(state, token).ConfigureAwait(false);
        if (result is null)
            return null;
        try
        {
            return await scheduler
                .RunAsync(
                    (_, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return CudaPacket.Bind(
                            state,
                            result.Graph,
                            result.Values,
                            result.Epoch,
                            eligibility
                        );
                    },
                    token
                )
                .ConfigureAwait(false);
        }
        catch (CudaExecutionException error)
        {
            SetFailure(error);
            throw;
        }
    }

    internal async Task<CudaRawResult?> EvaluateRawAsync(
        PublicState state,
        CancellationToken token = default
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (failure is not null)
                throw failure;
            if (!Supports(state))
            {
                unsupported++;
                return null;
            }
            EnsureStarted();
        }
        if (!await WaitForDeviceAsync(token).ConfigureAwait(false))
            return null;
        Task<CudaGraphCatalog?> preparation;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (failure is not null)
                throw failure;
            preparation = catalogTask ??= Prepare();
        }
        CudaGraphCatalog? catalog = await preparation.WaitAsync(token).ConfigureAwait(false);
        if (catalog is null)
        {
            Interlocked.Increment(ref capacityRejections);
            return null;
        }
        CudaGraph graph = catalog.Get(
            new(state.Remaining[0], state.Remaining[1], state.Remaining[2])
        );
        if (!graph.IsDoubleExact)
        {
            Interlocked.Increment(ref unsupported);
            return null;
        }
        var job = new Job(
            graph,
            state.Unknown,
            checked((ulong)Interlocked.Increment(ref epoch)),
            token
        );
        try
        {
            await queue.Writer.WriteAsync(job, token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            lock (gate)
                throw failure ?? new ObjectDisposedException(nameof(CudaOwner));
        }
        return await job.Completion.Task.ConfigureAwait(false);
    }

    private async Task<CudaGraphCatalog?> Prepare()
    {
        IDisposable? retained = null;
        try
        {
            retained = resources.Reserve(HostBytes);
            using var temporary = await resources
                .ReserveAsync(CompilerBytes, shutdown.Token)
                .ConfigureAwait(false);
            long start = clock.GetTimestamp();
            CudaGraphCatalog catalog = await scheduler
                .RunAsync((_, token) => compile(token), shutdown.Token)
                .ConfigureAwait(false);
            if (catalog.RetainedBytes > 512L << 20)
                throw new SamplerLimitException("CUDA retained catalog capacity exceeded.");
            hostReservation = retained;
            retained = null;
            Interlocked.Increment(ref catalogBuilds);
            logger.ZLogInformation(
                $"CUDA catalog compiled: roots={catalog.Graphs.Length}, sharedNodes={catalog.SharedNodeCount}, sharedEdges={catalog.SharedEdgeCount}, retainedBytes={catalog.RetainedBytes}, elapsedMilliseconds={clock.GetElapsedTime(start).TotalMilliseconds}"
            );
            return catalog;
        }
        catch (SamplerLimitException error)
        {
            logger.ZLogWarning(
                error,
                $"CUDA host graph capacity is unavailable; the exact request will use CPU."
            );
            return null;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            SetFailure(error);
            throw;
        }
        finally
        {
            retained?.Dispose();
        }
    }

    // Called with gate held. A thread that never started cannot publish its own shutdown.
    private void EnsureStarted()
    {
        if (started)
            return;
        try
        {
            var thread = new Thread(Work)
            {
                IsBackground = true,
                Name = "SchaleImRunner CUDA owner",
            };
            if (startThread is null)
                thread.Start();
            else
                startThread(thread);
            started = true;
        }
        catch (Exception error)
        {
            failure = error;
            queue.Writer.TryComplete();
            ready.TrySetResult(false);
            finished.TrySetResult();
            throw;
        }
    }

    private async Task<bool> WaitForDeviceAsync(CancellationToken token)
    {
        if (await ready.Task.WaitAsync(token).ConfigureAwait(false))
            return true;
        CountUnavailable();
        return false;
    }

    private void CountUnavailable()
    {
        if (initialCapacityRejected)
            Interlocked.Increment(ref capacityRejections);
        else
            Interlocked.Increment(ref unavailable);
    }

    private void Work()
    {
        ICudaOwnerDevice? device = null;
        var residents = new Dictionary<CudaRootSpec, Resident>();
        var lru = new LinkedList<Resident>();
        try
        {
            try
            {
                device = createDevice();
            }
            catch (CudaUnavailableException error)
            {
                logger.ZLogWarning(
                    $"CUDA device unavailable. GPU requests will use CPU. Reason={error.Message}"
                );
                ready.TrySetResult(false);
                return;
            }
            catch (CudaCapacityException error)
            {
                initialCapacityRejected = true;
                logger.ZLogWarning(
                    error,
                    $"CUDA initialization capacity is unavailable; exact requests will use CPU."
                );
                ready.TrySetResult(false);
                return;
            }
            ready.TrySetResult(true);
            // Only the dedicated driver thread blocks here; it never owns a CPU scheduler slot.
            while (queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (queue.Reader.TryRead(out Job? job))
                {
                    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                        job.Token,
                        shutdown.Token
                    );
                    try
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        lock (gate)
                        {
                            if (failure is not null)
                                throw failure;
                        }
                        if (job.Mixed is not null)
                        {
                            while (job.MixedDeviceBytes > deviceBudget - deviceBytes)
                            {
                                Resident oldest = lru.First!.Value;
                                oldest.Handle.Dispose();
                                residents.Remove(oldest.Spec);
                                lru.RemoveFirst();
                                Interlocked.Add(ref deviceBytes, -oldest.Bytes);
                                Interlocked.Increment(ref evictions);
                                Volatile.Write(ref residentRoots, residents.Count);
                            }
                            job.Mixed(device, cancellation.Token);
                            continue;
                        }
                        if (!residents.TryGetValue(job.Graph.RootSpec, out Resident? resident))
                        {
                            long estimate = device.EstimateBytes(job.Graph);
                            if (estimate <= 0 || estimate > deviceBudget)
                            {
                                Interlocked.Increment(ref capacityRejections);
                                job.Completion.TrySetResult(null);
                                continue;
                            }
                            while (estimate > deviceBudget - deviceBytes)
                            {
                                Resident oldest = lru.First!.Value;
                                oldest.Handle.Dispose();
                                residents.Remove(oldest.Spec);
                                lru.RemoveFirst();
                                Interlocked.Add(ref deviceBytes, -oldest.Bytes);
                                Interlocked.Increment(ref evictions);
                                Volatile.Write(ref residentRoots, residents.Count);
                            }
                            IDisposable handle;
                            try
                            {
                                handle = device.Upload(job.Graph, estimate);
                            }
                            catch (CudaCapacityException error)
                            {
                                Interlocked.Increment(ref capacityRejections);
                                logger.ZLogWarning(
                                    error,
                                    $"CUDA allocation rejected before execution; using CPU."
                                );
                                job.Completion.TrySetResult(null);
                                continue;
                            }
                            resident = new(job.Graph.RootSpec, handle, estimate);
                            resident.Node = lru.AddLast(resident);
                            residents.Add(resident.Spec, resident);
                            Interlocked.Add(ref deviceBytes, estimate);
                            Interlocked.Exchange(
                                ref peakDeviceBytes,
                                Math.Max(peakDeviceBytes, deviceBytes)
                            );
                            Interlocked.Increment(ref uploads);
                            Volatile.Write(ref residentRoots, residents.Count);
                        }
                        else
                        {
                            lru.Remove(resident.Node!);
                            lru.AddLast(resident.Node!);
                        }
                        long start = clock.GetTimestamp();
                        CudaExactValues values = device.Evaluate(
                            resident.Handle,
                            job.Unknown,
                            job.Epoch,
                            cancellation.Token
                        );
                        cancellation.Token.ThrowIfCancellationRequested();
                        if (values.Epoch != job.Epoch || values.Flags != 0)
                            throw new CudaExecutionException(
                                "CUDA completion epoch or validation flags differ."
                            );
                        Interlocked.Increment(ref executions);
                        logger.ZLogDebug(
                            $"CUDA exact request completed: epoch={job.Epoch}, elapsedMilliseconds={clock.GetElapsedTime(start).TotalMilliseconds}, deviceBytes={deviceBytes}"
                        );
                        job.Completion.TrySetResult(new(job.Graph, values, job.Epoch));
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        job.MixedFailure?.Invoke(
                            new OperationCanceledException(cancellation.Token)
                        );
                        if (job.MixedFailure is null)
                            job.Completion.TrySetCanceled(cancellation.Token);
                    }
                    catch (Exception error)
                    {
                        SetFailure(error);
                        job.MixedFailure?.Invoke(error);
                        if (job.MixedFailure is null)
                            job.Completion.TrySetException(error);
                    }
                }
            }
        }
        catch (Exception error)
        {
            SetFailure(error);
            ready.TrySetException(error);
        }
        finally
        {
            queue.Writer.TryComplete();
            while (queue.Reader.TryRead(out Job? pending))
            {
                var error = failure ?? new ObjectDisposedException(nameof(CudaOwner));
                pending.MixedFailure?.Invoke(error);
                if (pending.MixedFailure is null)
                    pending.Completion.TrySetException(error);
            }
            foreach (var resident in residents.Values)
                try
                {
                    resident.Handle.Dispose();
                }
                catch (Exception error)
                {
                    SetFailure(error);
                }
            try
            {
                device?.Dispose();
            }
            catch (Exception error)
            {
                SetFailure(error);
            }
            Interlocked.Exchange(ref deviceBytes, 0);
            Volatile.Write(ref residentRoots, 0);
            finished.TrySetResult();
        }
    }

    private void SetFailure(Exception error)
    {
        lock (gate)
            failure ??= error;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
            return new(disposal ??= Stop());
    }

    private async Task Stop()
    {
        disposed = true;
        shutdown.Cancel();
        queue.Writer.TryComplete();
        if (!started)
            finished.TrySetResult();
        Task<CudaGraphCatalog?>? preparation = catalogTask;
        if (preparation is not null)
            try
            {
                await preparation.ConfigureAwait(false);
            }
            catch
            { /* The requesting tasks retain the original failure. */
            }
        await finished.Task.ConfigureAwait(false);
        Task drain;
        lock (gate)
            drain = requestsDrained?.Task ?? Task.CompletedTask;
        await drain.ConfigureAwait(false);
        hostReservation?.Dispose();
        hostReservation = null;
        catalogTask = null;
        shutdown.Dispose();
        if (failure is not null)
            throw failure;
    }

    private sealed class Resident(CudaRootSpec spec, IDisposable handle, long bytes)
    {
        public readonly CudaRootSpec Spec = spec;
        public readonly IDisposable Handle = handle;
        public readonly long Bytes = bytes;
        public LinkedListNode<Resident>? Node;
    }

    private sealed class Job(CudaGraph graph, ulong unknown, ulong epoch, CancellationToken token)
    {
        public long MixedDeviceBytes;
        public Action<ICudaOwnerDevice, CancellationToken>? Mixed;
        public Action<Exception>? MixedFailure;
        public readonly CudaGraph Graph = graph;
        public readonly ulong Unknown = unknown,
            Epoch = epoch;
        public readonly CancellationToken Token = token;
        public readonly TaskCompletionSource<CudaRawResult?> Completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
    }

    private sealed class NativeDevice : ICudaOwnerDevice
    {
        private readonly CudaExactDevice device = new();

        public float[]? EvaluateMixed(
            CudaMixedGraph graph,
            long maxBytes,
            CancellationToken token
        ) => device.EvaluateMixed(graph, maxBytes, token);

        public long EstimateBytes(CudaGraph graph) => CudaExactDevice.EstimateBytes(graph);

        public IDisposable Upload(CudaGraph graph, long maxBytes) => device.Upload(graph, maxBytes);

        public CudaExactValues Evaluate(
            IDisposable resident,
            ulong unknown,
            ulong epoch,
            CancellationToken token
        ) => device.Evaluate((CudaExactGraph)resident, unknown, epoch, token);

        public void Dispose() => device.Dispose();
    }
}
