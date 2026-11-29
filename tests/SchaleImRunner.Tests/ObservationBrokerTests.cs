using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class ObservationBrokerTests
{
    [Test]
    public async Task DisposalCancelsExternalSliceBeforeWaitingForQueuedParent()
    {
        var broker = Broker(new ObservationKernel(), new() { Workers = 1 });
        using var entered = new ManualResetEventSlim();
        var running = broker.Scheduler.RunAsync(
            (arena, token) =>
            {
                entered.Set();
                if (!token.WaitHandle.WaitOne(Timeout))
                    throw new TimeoutException("Scheduler shutdown did not cancel its slice.");
                token.ThrowIfCancellationRequested();
                return 0;
            }
        );
        try
        {
            await Task.Run(() =>
                {
                    if (!entered.Wait(Timeout))
                        throw new TimeoutException("External slice did not start.");
                })
                .WaitAsync(Timeout);
            var queued = broker.RequestParentAsync(State());
            await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
            await Assert
                .That(async () => await running.WaitAsync(Timeout))
                .Throws<OperationCanceledException>();
            await Assert
                .That(async () => await queued.WaitAsync(Timeout))
                .Throws<ObjectDisposedException>();
            await Assert.That(broker.Snapshot.Pending).IsEqualTo(0);
            await Assert.That(broker.Snapshot.ActiveWorkers).IsEqualTo(0);
            await Assert.That(broker.Snapshot.OutstandingRequests).IsEqualTo(0);
            await Assert.That(broker.Snapshot.ActiveReservedBytes).IsEqualTo(0L);
        }
        finally
        {
            await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task ParentRequestsUseTheSharedSchedulerAndKeepTheirOwnCacheContract()
    {
        using var kernel = new GatedKernel(1);
        var broker = Broker(kernel, new() { Workers = 1 });
        using var occupied = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            var slice = broker.Scheduler.RunAsync(
                (arena, token) =>
                {
                    occupied.Set();
                    if (!release.Wait(Timeout, token))
                        throw new TimeoutException("Shared CPU gate timed out.");
                    return 1;
                }
            );
            await Task.Run(() =>
                {
                    if (!occupied.Wait(Timeout))
                        throw new TimeoutException("Shared CPU slice did not start.");
                })
                .WaitAsync(Timeout);
            var requested = broker.RequestParentAsync(State());
            var joined = broker.RequestParentAsync(State(count: 2, discovered: true));
            await Assert.That(requested.IsCompleted).IsFalse();
            release.Set();
            await slice.WaitAsync(Timeout);
            using var parent = await requested.WaitAsync(Timeout);
            using var same = await joined.WaitAsync(Timeout);
            await Assert.That(parent.Parent.Total).IsEqualTo((UInt128)4);
            await Assert.That(ReferenceEquals(parent.Parent, same.Parent)).IsTrue();
            await Assert.That(() => parent.Bundle).Throws<InvalidOperationException>();
            using var cached = await broker.RequestParentAsync(State()).WaitAsync(Timeout);
            await Assert.That(broker.Snapshot.CacheHits).IsEqualTo(1L);
            var full = broker.RequestAsync(State());
            await kernel.Entered[0].Task.WaitAsync(Timeout);
            kernel.Release[0].Set();
            using var bundle = await full.WaitAsync(Timeout);
            await Assert.That(bundle.Parent.Total).IsEqualTo(parent.Parent.Total);
            await Assert.That(bundle.Bundle.Parent.Total).IsEqualTo(parent.Parent.Total);
            await Assert.That(broker.Snapshot.Executions).IsEqualTo(2L);
        }
        finally
        {
            release.Set();
            kernel.OpenAll();
            await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        await Assert.That(broker.Snapshot.LivePacketBytes).IsEqualTo(0L);
        await Assert.That(broker.Snapshot.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task InfrastructureFaultFailsEveryWaiterBeforePublishing(bool failClock)
    {
        using var failure = new FailureGate();
        var broker = new ObservationBroker(
            new ObservationKernel(),
            failClock ? NullLogger<ObservationBroker>.Instance : new ThrowingLogger(failure),
            failClock ? new ThrowingClock(failure) : TimeProvider.System,
            new() { Workers = 1 }
        );
        try
        {
            var first = broker.RequestAsync(State());
            await failure.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var joined = broker.RequestAsync(State());
            var queued = broker.RequestAsync(State(7));
            failure.Release.Set();
            foreach (var request in new[] { first, joined, queued })
                await Assert
                    .That(async () => await request.WaitAsync(TimeSpan.FromSeconds(5)))
                    .Throws<ApplicationException>();
            await Assert
                .That(async () =>
                    await broker.RequestAsync(State(3)).WaitAsync(TimeSpan.FromSeconds(5))
                )
                .Throws<InvalidOperationException>();
        }
        finally
        {
            failure.Release.Set();
            await broker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        var snapshot = broker.Snapshot;
        await Assert.That(snapshot.Pending).IsEqualTo(0);
        await Assert.That(snapshot.ActiveWorkers).IsEqualTo(0);
        await Assert.That(snapshot.OutstandingRequests).IsEqualTo(0);
        await Assert.That(snapshot.CacheBytes).IsEqualTo(0L);
        await Assert.That(snapshot.LivePacketBytes).IsEqualTo(0L);
        await Assert.That(snapshot.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task UnknownKernelProfileIsRejectedBeforeWorkersStart()
    {
        await Assert.That(() => Broker(new UnknownProfileKernel())).Throws<ArgumentException>();
    }

    private sealed class FailureGate : IDisposable
    {
        public readonly TaskCompletionSource Entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public readonly ManualResetEventSlim Release = new();

        public void Throw()
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Infrastructure failure gate timed out.");
            throw new ApplicationException("Injected infrastructure failure.");
        }

        public void Dispose() => Release.Dispose();
    }

    private sealed class ThrowingClock(FailureGate failure) : TimeProvider
    {
        public override long GetTimestamp()
        {
            failure.Throw();
            return 0;
        }
    }

    private sealed class ThrowingLogger(FailureGate failure) : ILogger<ObservationBroker>
    {
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Debug;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel == LogLevel.Debug)
                failure.Throw();
        }
    }

    private sealed class UnknownProfileKernel : IObservationKernel
    {
        public ReadOnlySpan<byte> NumericProfile => "unknown-profile"u8;

        public ObservationBundle Evaluate(
            PublicState state,
            WorkerArena arena,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("Rejected kernels must not execute.");
    }

    [Test]
    public async Task LruEvictionReleasesOnlyTheCacheReference()
    {
        long budget;
        using (var arena = new WorkerArena())
            budget = new ObservationKernel().Evaluate(State(), arena).PayloadBytes;
        using var kernel = new GatedKernel(0);
        var broker = Broker(kernel, new() { Workers = 1, CacheBytes = budget });
        try
        {
            using var pinned = await broker.RequestAsync(State()).WaitAsync(Timeout);
            byte[] original = Fingerprint(pinned.Bundle);
            using (var other = await broker.RequestAsync(State(7)).WaitAsync(Timeout))
                await Assert
                    .That(broker.Snapshot.LivePacketBytes > broker.Snapshot.CacheBytes)
                    .IsTrue();
            using var recomputed = await broker.RequestAsync(State()).WaitAsync(Timeout);
            await Assert.That(broker.Snapshot.Executions).IsEqualTo(3L);
            await Assert.That(Fingerprint(pinned.Bundle).SequenceEqual(original)).IsTrue();
            await Assert.That(broker.Snapshot.CacheBytes <= budget).IsTrue();
        }
        finally
        {
            await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        await Assert.That(broker.Snapshot.LivePacketBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task RetainedImmutableParentSurvivesLeaseReleaseAndWorkerReuse()
    {
        var broker = Broker(new ObservationKernel(), new() { Workers = 1, CacheBytes = 0 });
        ExactAnalysis retained;
        using (var lease = await broker.RequestParentAsync(State()).WaitAsync(Timeout))
            retained = lease.Parent;
        var candidates = retained.Candidates.ToArray();
        var hits = retained.Hits.ToArray();
        for (int i = 0; i < 3; i++)
        {
            using var other = await broker.RequestParentAsync(State(7)).WaitAsync(Timeout);
        }
        await broker.DisposeAsync();
        await Assert.That(retained.Candidates.SequenceEqual(candidates)).IsTrue();
        await Assert.That(retained.Hits.SequenceEqual(hits)).IsTrue();
        await Assert.That(broker.Snapshot.LivePacketBytes).IsEqualTo(0L);
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static PublicState State(ulong unknown = 15, int count = 1, bool discovered = false) =>
        new(
            new Preset("tiny"u8, new(1, 1, count), new(1, 1, 0), new(1, 1, 0)),
            Cells.All & ~unknown,
            discovered ? [new Placement(0, 16)] : []
        );

    private static ObservationBroker Broker(
        IObservationKernel kernel,
        ObservationBrokerOptions? options = null
    ) => new(kernel, NullLogger<ObservationBroker>.Instance, TimeProvider.System, options);

    [Test]
    public async Task EquivalentPosteriorsShareWorkAndOneCancellationDoesNotCancelAnother()
    {
        using var kernel = new GatedKernel(1);
        await using var broker = Broker(kernel, new() { Workers = 1 });
        using var cancellation = new CancellationTokenSource();
        var first = broker.RequestAsync(State(), cancellation.Token);
        await kernel.Entered[0].Task.WaitAsync(Timeout);
        var second = broker.RequestAsync(State(count: 2, discovered: true));
        cancellation.Cancel();
        await Assert
            .That(async () => await first.WaitAsync(Timeout))
            .Throws<OperationCanceledException>();
        kernel.Release[0].Set();
        using var lease = await second.WaitAsync(Timeout);
        await Assert.That(lease.Bundle.Parent.Total).IsEqualTo((UInt128)4);
        await Assert.That(broker.Snapshot.Executions).IsEqualTo(1L);
        await Assert.That(broker.Snapshot.PendingJoins).IsEqualTo(1L);
        await Assert.That(kernel.CanceledCalls).IsEqualTo(0);
    }

    [Test]
    public async Task AbandonedLateCompletionCannotSatisfyTheNextEpoch()
    {
        using var kernel = new GatedKernel(2, ignoreCancellation: true);
        var broker = Broker(kernel, new() { Workers = 2, CacheBytes = 100_000 });
        try
        {
            using var cancellation = new CancellationTokenSource();
            var abandoned = broker.RequestAsync(State(), cancellation.Token);
            await kernel.Entered[0].Task.WaitAsync(Timeout);
            cancellation.Cancel();
            await Assert
                .That(async () => await abandoned.WaitAsync(Timeout))
                .Throws<OperationCanceledException>();
            var next = broker.RequestAsync(State());
            await kernel.Entered[1].Task.WaitAsync(Timeout);
            kernel.Release[0].Set();
            await kernel.Exited[0].Task.WaitAsync(Timeout);
            await Assert.That(next.IsCompleted).IsFalse();
            kernel.Release[1].Set();
            using (var lease = await next.WaitAsync(Timeout))
                await Assert.That(lease.Bundle.Parent.Total).IsEqualTo((UInt128)4);
        }
        finally
        {
            kernel.OpenAll();
            await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        await Assert.That(broker.Snapshot.Executions).IsEqualTo(2L);
        await Assert.That(broker.Snapshot.LivePacketBytes).IsEqualTo(0L);
        await Assert.That(broker.Snapshot.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ImpossibleStateOnlyFailsItsOwnRequest(bool parentOnly)
    {
        using var kernel = new GatedKernel(1);
        await using var broker = Broker(kernel, new() { Workers = 2 });
        using var warm = await broker.RequestParentAsync(State()).WaitAsync(Timeout);
        var pending = broker.RequestAsync(State(7));
        await kernel.Entered[0].Task.WaitAsync(Timeout);
        try
        {
            var impossible = State(unknown: 1, count: 2);
            var rejected = parentOnly
                ? broker.RequestParentAsync(impossible)
                : broker.RequestAsync(impossible);
            await Assert
                .That(async () => await rejected.WaitAsync(Timeout))
                .Throws<InconsistentPublicStateException>();
        }
        finally
        {
            kernel.OpenAll();
        }
        using var completed = await pending.WaitAsync(Timeout);
        await Assert.That(completed.Bundle.Parent.Total).IsEqualTo((UInt128)3);
        using var cached = await broker.RequestParentAsync(State()).WaitAsync(Timeout);
        await Assert.That(ReferenceEquals(cached.Parent, warm.Parent)).IsTrue();
        using var next = await broker.RequestAsync(State(3)).WaitAsync(Timeout);
        await Assert.That(next.Bundle.Parent.Total).IsEqualTo((UInt128)2);
    }

    [Test]
    public async Task KernelFaultBroadcastsAndClosesAdmission()
    {
        using var kernel = new GatedKernel(2, failFirst: true);
        var broker = Broker(kernel, new() { Workers = 2 });
        try
        {
            var first = broker.RequestAsync(State());
            await kernel.Entered[0].Task.WaitAsync(Timeout);
            var joined = broker.RequestAsync(State());
            var other = broker.RequestAsync(State(7));
            await kernel.Entered[1].Task.WaitAsync(Timeout);
            kernel.Release[0].Set();
            await Assert
                .That(async () => await first.WaitAsync(Timeout))
                .Throws<ArithmeticException>();
            await Assert
                .That(async () => await joined.WaitAsync(Timeout))
                .Throws<ArithmeticException>();
            await Assert
                .That(async () => await other.WaitAsync(Timeout))
                .Throws<ArithmeticException>();
            await Assert
                .That(async () => await broker.RequestAsync(State(3)).WaitAsync(Timeout))
                .Throws<InvalidOperationException>();
        }
        finally
        {
            kernel.OpenAll();
            await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        await Assert.That(broker.Snapshot.OutstandingRequests).IsEqualTo(0);
        await Assert.That(broker.Snapshot.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task AdmissionCancellationAndCacheEvictionKeepLeasedPacketsAlive()
    {
        using var kernel = new GatedKernel(1);
        var broker = Broker(
            kernel,
            new()
            {
                Workers = 1,
                MaxPending = 1,
                MaxSubscribers = 1,
                CacheBytes = 100_000,
            }
        );
        try
        {
            var first = broker.RequestAsync(State());
            await kernel.Entered[0].Task.WaitAsync(Timeout);
            using var cancellation = new CancellationTokenSource();
            var waiting = broker.RequestAsync(State(7), cancellation.Token);
            cancellation.Cancel();
            await Assert
                .That(async () => await waiting.WaitAsync(Timeout))
                .Throws<OperationCanceledException>();
            kernel.Release[0].Set();
            using (var lease = await first.WaitAsync(Timeout))
            {
                await Assert.That(broker.Snapshot.Executions).IsEqualTo(1L);
                await Assert.That(lease.Bundle.Parent.Total).IsEqualTo((UInt128)4);
            }
            using var cached = await broker.RequestAsync(State()).WaitAsync(Timeout);
            await Assert.That(broker.Snapshot.CacheHits).IsEqualTo(1L);
        }
        finally
        {
            kernel.OpenAll();
            await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
        }
        await Assert.That(broker.Snapshot.LivePacketBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task WorkerCountsProduceIdenticalOwnedResultsAndNeverShareActiveArenas()
    {
        byte[][] expected = [];
        foreach (int workers in new[] { 1, 8 })
        {
            using var kernel = new GatedKernel(0);
            var broker = Broker(kernel, new() { Workers = workers, CacheBytes = 0 });
            try
            {
                var requests = Enumerable
                    .Range(1, 8)
                    .Select(i => broker.RequestAsync(State((ulong)i)))
                    .ToArray();
                var leases = await Task.WhenAll(requests).WaitAsync(Timeout);
                byte[][] actual = leases.Select(lease => Fingerprint(lease.Bundle)).ToArray();
                for (int i = 0; i < 8; i++)
                {
                    using var reused = await broker
                        .RequestAsync(State((ulong)(i + 16)))
                        .WaitAsync(Timeout);
                    await Assert
                        .That(Fingerprint(leases[i].Bundle).SequenceEqual(actual[i]))
                        .IsTrue();
                    leases[i].Dispose();
                }
                if (workers == 1)
                    expected = actual;
                else
                    for (int i = 0; i < 8; i++)
                        await Assert.That(actual[i].SequenceEqual(expected[i])).IsTrue();
                await Assert.That(kernel.OverlappedArena).IsFalse();
            }
            finally
            {
                await broker.DisposeAsync().AsTask().WaitAsync(Timeout);
            }
            await Assert.That(broker.Snapshot.ActiveReservedBytes).IsEqualTo(0L);
            await Assert.That(broker.Snapshot.ActiveWorkers).IsEqualTo(0);
        }
    }

    private static byte[] Fingerprint(ObservationBundle bundle)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Number(UInt128 value)
        {
            writer.Write((ulong)value);
            writer.Write((ulong)(value >> 64));
        }
        Number(bundle.Parent.Total);
        foreach (var hit in bundle.Parent.Hits)
            Number(hit);
        foreach (var hit in bundle.HitChildren)
        {
            writer.Write(hit.Placement.Kind);
            writer.Write(hit.Placement.Mask);
            Number(hit.Summary.Total);
            foreach (var value in hit.Summary.Hits)
                Number(value);
        }
        foreach (var miss in bundle.MissChildren)
        {
            writer.Write(miss.Cell);
            Number(miss.Summary.Total);
            foreach (var value in miss.Summary.Hits)
                Number(value);
        }
        return System.Security.Cryptography.SHA256.HashData(stream.ToArray());
    }

    private sealed class GatedKernel : IObservationKernel, IDisposable
    {
        public ReadOnlySpan<byte> NumericProfile => ObservationKernel.NumericProfile;
        private readonly ObservationKernel inner = new();
        private readonly ConcurrentDictionary<WorkerArena, byte> active = new();
        private readonly bool ignoreCancellation,
            failFirst;
        private int calls,
            canceled;
        public bool OverlappedArena { get; private set; }
        public int CanceledCalls => canceled;
        public TaskCompletionSource[] Entered { get; }
        public TaskCompletionSource[] Exited { get; }
        public ManualResetEventSlim[] Release { get; }

        public GatedKernel(int gates, bool ignoreCancellation = false, bool failFirst = false)
        {
            this.ignoreCancellation = ignoreCancellation;
            this.failFirst = failFirst;
            Entered = Enumerable
                .Range(0, gates)
                .Select(_ => new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                ))
                .ToArray();
            Exited = Enumerable
                .Range(0, gates)
                .Select(_ => new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                ))
                .ToArray();
            Release = Enumerable.Range(0, gates).Select(_ => new ManualResetEventSlim()).ToArray();
        }

        public ObservationBundle Evaluate(
            PublicState state,
            WorkerArena arena,
            CancellationToken cancellationToken = default
        )
        {
            int call = Interlocked.Increment(ref calls) - 1;
            if (!active.TryAdd(arena, 0))
                OverlappedArena = true;
            try
            {
                if (call < Entered.Length)
                {
                    Entered[call].TrySetResult();
                    if (
                        !Release[call]
                            .Wait(
                                Timeout,
                                ignoreCancellation ? CancellationToken.None : cancellationToken
                            )
                    )
                        throw new TimeoutException("Test kernel gate timed out.");
                }
                if (failFirst && call == 0)
                    throw new ArithmeticException("Injected kernel fault.");
                return inner.Evaluate(
                    state,
                    arena,
                    ignoreCancellation ? CancellationToken.None : cancellationToken
                );
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref canceled);
                throw;
            }
            finally
            {
                active.TryRemove(arena, out _);
                if (call < Exited.Length)
                    Exited[call].TrySetResult();
            }
        }

        public void OpenAll()
        {
            foreach (var release in Release)
                release.Set();
        }

        public void Dispose()
        {
            OpenAll();
            foreach (var release in Release)
                release.Dispose();
        }
    }
}
