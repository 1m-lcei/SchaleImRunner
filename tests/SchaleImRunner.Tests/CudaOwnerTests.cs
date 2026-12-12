using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Cuda;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Cuda")]
public class CudaOwnerTests
{
    private static readonly Lazy<CudaGraphCatalog> Catalog = new(() =>
        CudaGraphCatalog.CreateDefault()
    );

    [Test]
    public async Task MixedTransientWorkPreservesExactResidentsUnlessItsBudgetNeedsLruEviction()
    {
        var state = new PublicState(Presets.Get("PS18"u8));
        using var arena = new WorkerArena();
        long mixedBytes = ObservationKernel.CreateMixedGraph(state, arena, default).DeviceBytes;
        foreach (bool evict in new[] { false, true })
        {
            using var resources = new RunResources();
            await using var scheduler = new CpuScheduler(1);
            var device = new FakeDevice();
            var owner = Owner(resources, scheduler, device, mixedBytes + (evict ? 50 : 100));
            try
            {
                Check(
                    await owner.EvaluateRawAsync(State(0)) is not null,
                    "Exact resident was not admitted."
                );
                Check(
                    await owner.TryEvaluateAsync(state) is null,
                    "Fake mixed device unexpectedly produced rows."
                );
                var snapshot = owner.Snapshot;
                Check(
                    snapshot.Evictions == (evict ? 1 : 0)
                        && snapshot.ResidentRoots == (evict ? 0 : 1)
                        && snapshot.DeviceBytes == (evict ? 0 : 100),
                    "Mixed work did not preserve exact LRU/budget accounting."
                );
            }
            finally
            {
                await owner.DisposeAsync();
            }
            Check(
                resources.Snapshot.ReservedBytes == 0,
                "Mixed/exact transition leaked reservations."
            );
        }
    }

    [Test]
    public async Task ByteBudgetEvictsCompletedLeastRecentlyUsedResidents()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        var device = new FakeDevice();
        var owner = Owner(resources, scheduler, device, 200);
        try
        {
            foreach (int root in new[] { 0, 1, 2, 0 })
                Check(
                    await owner.EvaluateRawAsync(State(root)) is not null,
                    "Eligible request fell back."
                );
            var snapshot = owner.Snapshot;
            Check(
                snapshot.Uploads == 4 && snapshot.Evictions == 2 && snapshot.ResidentRoots == 2,
                "LRU did not evict by byte budget."
            );
            Check(
                snapshot.DeviceBytes == 200
                    && snapshot.PeakDeviceBytes == 200
                    && device.DisposedHandles == 2,
                "Resident accounting differs."
            );
            Check(
                device.MaximumActive == 1 && !device.FreedWhileActive,
                "Device work overlapped or an active buffer was freed."
            );
        }
        finally
        {
            await owner.DisposeAsync();
        }
        Check(device.DisposedHandles == 4 && device.Disposed, "Shutdown leaked handles or device.");
        Check(
            owner.Snapshot.DeviceBytes == 0
                && owner.Snapshot.HostReservedBytes == 0
                && resources.Snapshot.ReservedBytes == 0,
            "Shutdown leaked reservations."
        );
    }

    [Test]
    public async Task CapacityFallbackDoesNotExecuteOrPoisonOwnerButUnknownFailureDoes()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        var device = new FakeDevice { Bytes = 201 };
        var owner = Owner(resources, scheduler, device, 200);
        Check(
            await owner.EvaluateRawAsync(State(0)) is null
                && device.Evaluations == 0
                && device.UploadAttempts == 0,
            "Oversized resident reached upload or execution."
        );
        device.Bytes = 100;
        device.UploadError = new CudaCapacityException("known allocation capacity");
        Check(
            await owner.EvaluateRawAsync(State(0)) is null && !owner.Snapshot.Faulted,
            "Known allocation rejection poisoned owner."
        );
        device.UploadError = null;
        Check(
            await owner.EvaluateRawAsync(State(0)) is not null,
            "Capacity fallback prevented retry."
        );
        device.ExecutionError = new CudaExecutionException("unknown device failure");
        await Reject<CudaExecutionException>(() => owner.EvaluateRawAsync(State(0)));
        await Reject<CudaExecutionException>(() => owner.EvaluateRawAsync(State(1)));
        await Reject<CudaExecutionException>(() => owner.DisposeAsync().AsTask());
        Check(
            device.Disposed
                && owner.Snapshot.DeviceBytes == 0
                && owner.Snapshot.HostReservedBytes == 0
                && resources.Snapshot.ReservedBytes == 0,
            "Fault cleanup leaked ownership."
        );
    }

    [Test]
    public async Task QueuedAndInFlightCancellationWaitForDeviceCompletionBeforeFreeing()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        using var runningCancellation = new CancellationTokenSource();
        using var queuedCancellation = new CancellationTokenSource();
        var device = new FakeDevice { Release = release, Started = started };
        var owner = Owner(resources, scheduler, device, 200);
        Task<CudaRawResult?> running = owner.EvaluateRawAsync(State(0), runningCancellation.Token);
        Check(
            await Task.Run(() => started.Wait(TimeSpan.FromSeconds(30))),
            "Device did not start."
        );
        Task<CudaRawResult?> queued = owner.EvaluateRawAsync(State(1), queuedCancellation.Token);
        runningCancellation.Cancel();
        queuedCancellation.Cancel();
        Task disposing = owner.DisposeAsync().AsTask();
        try
        {
            Check(
                !running.IsCompleted && !disposing.IsCompleted && device.DisposedHandles == 0,
                "Cancellation freed buffers before device completion."
            );
        }
        finally
        {
            release.Set();
        }
        await Reject<OperationCanceledException>(() => running);
        await Reject<OperationCanceledException>(() => queued);
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        Check(
            device.Evaluations == 1
                && device.MaximumActive == 1
                && !device.FreedWhileActive
                && device.DisposedHandles == 1,
            "Queued cancellation executed or active buffer was freed."
        );
        Check(resources.Snapshot.ReservedBytes == 0, "Cancellation retained reservations.");
    }

    [Test]
    public async Task UnavailableDeviceSkipsCompilationAndDisposalCancelsWaitingCompiler()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        int compiled = 0;
        var unavailable = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            200,
            () => throw new CudaUnavailableException("no driver"),
            _ =>
            {
                Interlocked.Increment(ref compiled);
                return Catalog.Value;
            }
        );
        Check(
            await unavailable.EvaluateRawAsync(State(0)) is null && compiled == 0,
            "Unavailable owner compiled catalog."
        );
        await unavailable.DisposeAsync();
        var capacity = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            200,
            () => throw new CudaCapacityException("context allocation capacity"),
            _ =>
            {
                Interlocked.Increment(ref compiled);
                return Catalog.Value;
            }
        );
        Check(
            await capacity.EvaluateRawAsync(State(0)) is null && compiled == 0,
            "Initial capacity rejection compiled catalog."
        );
        Check(
            capacity.Snapshot.CapacityRejections == 1
                && capacity.Snapshot.UnavailableRequests == 0
                && !capacity.Snapshot.Faulted,
            "Initial capacity rejection was misclassified."
        );
        await capacity.DisposeAsync();
        Check(
            capacity.Snapshot.DeviceBytes == 0
                && capacity.Snapshot.HostReservedBytes == 0
                && resources.Snapshot.ReservedBytes == 0,
            "Initial capacity rejection leaked reservations."
        );
        using var started = new ManualResetEventSlim();
        var device = new FakeDevice();
        var waiting = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            200,
            () => device,
            token =>
            {
                started.Set();
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
                return Catalog.Value;
            }
        );
        var request = waiting.EvaluateRawAsync(State(0));
        Check(
            await Task.Run(() => started.Wait(TimeSpan.FromSeconds(10))),
            "Compiler did not start."
        );
        await waiting.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Reject<OperationCanceledException>(() => request);
        Check(
            device.Disposed
                && resources.Snapshot.ReservedBytes == 0
                && waiting.Snapshot.HostReservedBytes == 0,
            "Waiting compiler shutdown leaked resources."
        );
        using (var occupied = await resources.ReserveAsync(32 * RunResources.GiB))
        {
            var blockedDevice = new FakeDevice();
            var blocked = Owner(resources, scheduler, blockedDevice, 200);
            var blockedRequest = blocked.EvaluateRawAsync(State(0));
            Check(
                await blockedRequest.WaitAsync(TimeSpan.FromSeconds(10)) is not null,
                "Passive host estimates must not prevent accelerator compilation."
            );
            await blocked.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Check(
                blockedDevice.Disposed
                    && blocked.Snapshot.HostReservedBytes == 0
                    && resources.Snapshot.ReservedBytes == 32 * RunResources.GiB,
                "Accelerator shutdown leaked owner resources."
            );
        }
        var broken = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            200,
            () => throw new CudaExecutionException("context failure"),
            _ => Catalog.Value
        );
        await Reject<CudaExecutionException>(() => broken.EvaluateRawAsync(State(0)));
        await Reject<CudaExecutionException>(() => broken.EvaluateRawAsync(State(1)));
        await Reject<CudaExecutionException>(() => broken.DisposeAsync().AsTask());
        Check(
            resources.Snapshot.ReservedBytes == 0 && broken.Snapshot.Faulted,
            "Unknown initialization failure was treated as unavailability."
        );
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedInitializationCleanupCannotFallBackToCpu(bool capacity)
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        Exception initializationError = capacity
            ? new CudaCapacityException("context allocation capacity")
            : new CudaUnavailableException("unsupported image");
        var cleanupError = new CudaExecutionException("context cleanup failed");
        var failure = new CudaExecutionException(
            "CUDA initialization and cleanup both failed.",
            inner: new AggregateException(initializationError, cleanupError)
        );
        var owner = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            200,
            () => throw failure,
            _ => throw new InvalidOperationException("Failed initialization compiled the catalog.")
        );
        try
        {
            await owner.EvaluateRawAsync(State(0));
            throw new InvalidOperationException("Cleanup failure was treated as CPU fallback.");
        }
        catch (CudaExecutionException actual)
        {
            Check(
                ReferenceEquals(actual, failure)
                    && actual.InnerException is AggregateException errors
                    && errors.InnerExceptions.Count == 2
                    && ReferenceEquals(errors.InnerExceptions[0], initializationError)
                    && ReferenceEquals(errors.InnerExceptions[1], cleanupError),
                "Initialization or cleanup evidence was lost."
            );
        }
        await Reject<CudaExecutionException>(() => owner.EvaluateRawAsync(State(1)));
        await Reject<CudaExecutionException>(() => owner.DisposeAsync().AsTask());
        Check(
            owner.Snapshot.Faulted
                && owner.Snapshot.DeviceBytes == 0
                && owner.Snapshot.HostReservedBytes == 0
                && resources.Snapshot.ReservedBytes == 0,
            "Failed initialization cleanup left an active owner or leaked reservations."
        );
    }

    [Test]
    public async Task ThreadStartFailureDoesNotHangShutdown()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        var owner = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            200,
            () => new FakeDevice(),
            _ => Catalog.Value,
            _ => throw new ThreadStateException("start failed")
        );
        await Reject<ThreadStateException>(() => owner.EvaluateRawAsync(State(0)));
        await Reject<ThreadStateException>(() => owner.DisposeAsync().AsTask());
        Check(
            owner.Snapshot.Faulted && resources.Snapshot.ReservedBytes == 0,
            "Startup failure leaked resources."
        );
    }

    [Test]
    public async Task CachedCatalogCapacityFailureCountsEveryAffectedRequest()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        int builds = 0;
        await using var owner = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            200,
            () => new FakeDevice(),
            _ =>
            {
                builds++;
                throw new SamplerLimitException("diagnostic");
            }
        );
        await owner.EvaluateRawAsync(State(0));
        await owner.EvaluateRawAsync(State(1));
        Check(
            builds == 1 && owner.Snapshot.CapacityRejections == 2,
            "Capacity counters must count requests."
        );
    }

    private static CudaOwner Owner(
        RunResources resources,
        CpuScheduler scheduler,
        FakeDevice device,
        long bytes
    ) =>
        new(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            bytes,
            () => device,
            _ => Catalog.Value
        );

    private static PublicState State(int index)
    {
        var root = CudaGraphCatalog.SupportedRoots[index];
        return new(
            new Preset("owner-test"u8, new(1, 2, root.R0), new(1, 3, root.R1), new(1, 4, root.R2))
        );
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> operation)
        where T : Exception
    {
        try
        {
            await operation().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class FakeDevice : ICudaOwnerDevice
    {
        public long Bytes = 100;
        public Exception? UploadError,
            ExecutionError;
        public ManualResetEventSlim? Release,
            Started;
        public int Evaluations,
            UploadAttempts,
            DisposedHandles,
            MaximumActive;
        private int active;
        public bool Disposed,
            FreedWhileActive;

        public long EstimateBytes(CudaGraph graph) => Bytes;

        public IDisposable Upload(CudaGraph graph, long maxBytes)
        {
            UploadAttempts++;
            if (UploadError is not null)
                throw UploadError;
            return new Handle(this);
        }

        public CudaExactValues Evaluate(
            IDisposable resident,
            ulong unknown,
            ulong epoch,
            CancellationToken token
        )
        {
            int count = Interlocked.Increment(ref active);
            MaximumActive = Math.Max(MaximumActive, count);
            Evaluations++;
            try
            {
                Started?.Set();
                if (Release is not null && !Release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Fake device release timed out.");
                token.ThrowIfCancellationRequested();
                if (ExecutionError is not null)
                    throw ExecutionError;
                return new([1, epoch, 0], [], [], [], []);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        public void Dispose()
        {
            FreedWhileActive |= Volatile.Read(ref active) != 0;
            Disposed = true;
        }

        private sealed class Handle(FakeDevice owner) : IDisposable
        {
            public void Dispose()
            {
                owner.FreedWhileActive |= Volatile.Read(ref owner.active) != 0;
                owner.DisposedHandles++;
            }
        }
    }
}
