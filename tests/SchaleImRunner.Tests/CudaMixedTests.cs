using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Cuda;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Cuda")]
public class CudaMixedTests
{
    [Test]
    public void OrderedFp32DeviceRowsMatchTheCpuFmaOracle()
    {
        using var device = OpenDevice();
        var kernel = new ObservationKernel();
        using var arena = new WorkerArena();
        var states = new PublicState[]
        {
            new(Presets.Get("PS17"u8)),
            new(Presets.Get("PS18"u8)),
            new(Presets.Get("PS18"u8), 63UL),
            new(new Preset("singletons"u8, new(1, 1, 11), new(1, 1, 0), new(1, 1, 0))),
        };
        foreach (var state in states)
        {
            var graph = ObservationKernel.CreateMixedGraph(state, arena, default);
            var rows = device.EvaluateMixed(graph, 4L << 30);
            var actual = ObservationKernel.BindMixed(graph, rows);
            var expected = kernel.Evaluate(state, arena);
            SameBundle(actual, expected);
            var repeated = device.EvaluateMixed(graph, 4L << 30);
            Check(rows.AsSpan().SequenceEqual(repeated), "Repeated FP32 device values differ.");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var selected = ObservationKernel.CreateMixedGraph(states[2], arena, default);
        try
        {
            device.EvaluateMixed(selected, 4L << 30, cancelled.Token);
            throw new InvalidOperationException("Cancelled request executed.");
        }
        catch (OperationCanceledException) { }
        SameBundle(
            ObservationKernel.BindMixed(selected, device.EvaluateMixed(selected, 4L << 30)),
            kernel.Evaluate(states[2], arena)
        );
    }

    [Test]
    public async Task ActualMixedBrokerRouteMatchesCpuAndReleasesReservations()
    {
        var state = new PublicState(Presets.Get("PS18"u8));
        var kernel = new ObservationKernel();
        using var arena = new WorkerArena();
        var expected = kernel.Evaluate(state, arena);
        CudaOwner? owner = null;
        var broker = new ObservationBroker(
            kernel,
            NullLogger<ObservationBroker>.Instance,
            TimeProvider.System,
            new()
            {
                Workers = 1,
                CacheBytes = 0,
                Device = RunDevice.Cuda,
                CudaFactory = (resources, scheduler, logger, clock) =>
                    owner = new(resources, scheduler, logger, clock),
            }
        );
        try
        {
            using var lease = await broker.RequestAsync(state).WaitAsync(TimeSpan.FromSeconds(60));
            SameBundle(lease.Bundle, expected);
            var snapshot = owner!.Snapshot;
            Check(
                snapshot.MixedExecutions == 1
                    || snapshot.UnavailableRequests > 0
                    || snapshot.CapacityRejections > 0,
                "Mixed route silently bypassed CUDA."
            );
            Check(
                snapshot.CatalogBuilds == 0,
                "Mixed route compiled an unrelated exact graph catalog."
            );
        }
        finally
        {
            await broker.DisposeAsync();
        }
        Check(
            owner!.Snapshot.DeviceBytes == 0 && broker.Resources.Snapshot.ReservedBytes == 0,
            "Mixed route leaked reservations."
        );
    }

    [Test]
    public async Task MixedOwnerHandlesCapacityMidflightCancellationAndQueuedFatalFailure()
    {
        var state = new PublicState(Presets.Get("PS18"u8));
        using var arena = new WorkerArena();
        var eligibility = ObservationKernel.AnalyzeEligibility(state, arena);
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        var device = new MixedFakeDevice();
        var owner = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            4L << 30,
            () => device,
            _ =>
                throw new InvalidOperationException(
                    "Mixed requests must not compile the exact catalog."
                )
        );
        try
        {
            device.Error = new CudaCapacityException("injected");
            Check(
                await owner.TryEvaluateAsync(state) is null && !owner.Snapshot.Faulted,
                "Capacity rejection poisoned mixed owner."
            );
            device.Error = null;
            device.Started.Reset();
            device.Release.Reset();
            using var cancellation = new CancellationTokenSource();
            var cancelled = owner.TryEvaluateAsync(state, cancellation.Token);
            Check(device.Started.Wait(TimeSpan.FromSeconds(30)), "Mixed request did not start.");
            cancellation.Cancel();
            Check(
                !cancelled.IsCompleted
                    && owner.Snapshot.DeviceBytes > 0
                    && owner.Snapshot.HostReservedBytes >= (512L << 20),
                "Cancellation released in-flight buffers early."
            );
            device.Release.Set();
            await Reject<OperationCanceledException>(cancelled);
            Check(
                owner.Snapshot.DeviceBytes == 0 && !owner.Snapshot.Faulted,
                "Cancellation poisoned owner or leaked device reservation."
            );
            device.Started.Reset();
            device.Release.Reset();
            device.Error = new CudaExecutionException("injected");
            var first = owner.TryEvaluateAsync(state);
            Check(device.Started.Wait(TimeSpan.FromSeconds(30)), "Fatal request did not start.");
            var second = owner.TryEvaluateAsync(state);
            device.Release.Set();
            await Reject<CudaExecutionException>(first);
            await Reject<CudaExecutionException>(second);
        }
        finally
        {
            device.Release.Set();
            try
            {
                await owner.DisposeAsync();
            }
            catch (CudaExecutionException) { }
        }
        Check(
            resources.Snapshot.ReservedBytes == 0
                && owner.Snapshot.DeviceBytes == 0
                && device.Disposed,
            "Mixed fault path leaked resources."
        );
    }

    [Test]
    public async Task DisposingOwnerWaitsForCancelledQueuedPreflightAndItsHostReservation()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var blocker = scheduler.RunAsync(
            (_, _) =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException();
                return 0;
            }
        );
        Check(entered.Wait(TimeSpan.FromSeconds(30)), "Scheduler blocker did not start.");
        var owner = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            4L << 30,
            () =>
                throw new InvalidOperationException(
                    "Cancelled preflight must not initialize CUDA."
                ),
            _ =>
                throw new InvalidOperationException(
                    "Cancelled preflight must not compile a catalog."
                )
        );
        var request = owner.TryEvaluateAsync(new(Presets.Get("PS18"u8), 63UL));
        Check(
            owner.Snapshot.HostReservedBytes == (512L << 20),
            "Queued preflight did not retain host reservation."
        );
        var disposing = owner.DisposeAsync().AsTask();
        Check(
            !disposing.IsCompleted,
            "Owner disposal returned before its queued preflight drained."
        );
        release.Set();
        await blocker;
        await Reject<OperationCanceledException>(request);
        await disposing.WaitAsync(TimeSpan.FromSeconds(30));
        Check(
            owner.Snapshot.HostReservedBytes == 0 && resources.Snapshot.ReservedBytes == 0,
            "Disposed owner leaked queued preflight reservation."
        );
    }

    private static async Task Reject<T>(Task task)
        where T : Exception
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class MixedFakeDevice : ICudaOwnerDevice
    {
        internal readonly ManualResetEventSlim Started = new(false),
            Release = new(true);
        internal Exception? Error;
        internal bool Disposed;

        public float[]? EvaluateMixed(CudaMixedGraph graph, long maxBytes, CancellationToken token)
        {
            Started.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException();
            token.ThrowIfCancellationRequested();
            if (Error is not null)
                throw Error;
            return null;
        }

        public long EstimateBytes(CudaGraph graph) => throw new NotSupportedException();

        public IDisposable Upload(CudaGraph graph, long maxBytes) =>
            throw new NotSupportedException();

        public CudaExactValues Evaluate(
            IDisposable resident,
            ulong unknown,
            ulong epoch,
            CancellationToken token
        ) => throw new NotSupportedException();

        public void Dispose()
        {
            Disposed = true;
            Started.Dispose();
            Release.Dispose();
        }
    }

    private static CudaExactDevice OpenDevice()
    {
        try
        {
            return new();
        }
        catch (CudaUnavailableException error)
        {
            Skip.Test(error.Message);
            throw;
        }
    }

    internal static void SameBundle(ObservationBundle actual, ObservationBundle expected)
    {
        Check(
            actual.Parent.Total == expected.Parent.Total
                && actual.Parent.W == expected.Parent.W
                && actual.Parent.G == expected.Parent.G
                && actual.Parent.Hits.SequenceEqual(expected.Parent.Hits)
                && actual.Parent.Candidates.SequenceEqual(expected.Parent.Candidates),
            "Parent differs."
        );
        Check(
            actual.WasApproximate
                && expected.WasApproximate
                && actual.LogicalParentCountMemoNodes == expected.LogicalParentCountMemoNodes
                && actual.PositiveNodeCount == expected.PositiveNodeCount
                && actual.UsesWideLogicalCount == expected.UsesWideLogicalCount,
            "Profile or metadata differs."
        );
        Check(
            actual.HitChildren.Length == expected.HitChildren.Length
                && actual.MissChildren.Length == expected.MissChildren.Length,
            "Child count differs."
        );
        for (int p = 0; p < actual.HitChildren.Length; p++)
        {
            Check(
                actual.HitChildren[p].Placement == expected.HitChildren[p].Placement,
                "Hit identity differs."
            );
            SameChild(actual.HitChildren[p].Summary, expected.HitChildren[p].Summary);
        }
        for (int p = 0; p < actual.MissChildren.Length; p++)
        {
            Check(
                actual.MissChildren[p].Cell == expected.MissChildren[p].Cell,
                "Miss identity differs."
            );
            SameChild(actual.MissChildren[p].Summary, expected.MissChildren[p].Summary);
        }
    }

    private static void SameChild(ChildSummary actual, ChildSummary expected) =>
        Check(
            actual.Total == expected.Total
                && actual.W == expected.W
                && actual.BestHit == expected.BestHit
                && actual.WasApproximate == expected.WasApproximate
                && actual.Hits.SequenceEqual(expected.Hits),
            "Child vector differs."
        );

    private static void Check(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }
}
