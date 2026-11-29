using SchaleImRunner.Execution;

namespace SchaleImRunner.Tests;

public class ResourceTimingTests
{
    [Test]
    public async Task ClockFailuresReturnAdmissionAndReleaseReservations()
    {
        using var failedAdmission = new RunResources(1, new ThrowingClock(2));
        await Assert
            .That(async () => await failedAdmission.AcquireContinuationAsync())
            .Throws<InvalidOperationException>();
        Check(failedAdmission.Snapshot.ReservedBytes == 0);
        Check(failedAdmission.Snapshot.ActiveContinuationRoots == 0);
        Check(failedAdmission.Snapshot.ContinuationAdmissions == 0);
        using (
            var retry = await failedAdmission
                .AcquireContinuationAsync()
                .WaitAsync(TimeSpan.FromSeconds(5))
        )
            Check(failedAdmission.Snapshot.ActiveContinuationRoots == 1);

        using var failedRelease = new RunResources(1, new ThrowingClock(3));
        var ticket = await failedRelease.AcquireContinuationAsync();
        await Assert.That(() => ticket.Dispose()).Throws<InvalidOperationException>();
        ticket.Dispose();
        Check(failedRelease.Snapshot.ReservedBytes == 0);
        Check(failedRelease.Snapshot.ActiveContinuationRoots == 0);
        using (
            var retry = await failedRelease
                .AcquireContinuationAsync()
                .WaitAsync(TimeSpan.FromSeconds(5))
        )
            Check(failedRelease.Snapshot.ActiveContinuationRoots == 1);
    }

    [Test]
    public async Task ContinuationTimingCountsSuccessfulAdmissionsAndReleasedTicketsOnce()
    {
        var clock = new FakeTimeProvider();
        using var resources = new RunResources(1, clock);
        var first = await resources.AcquireContinuationAsync();
        var secondPending = resources.AcquireContinuationAsync();
        clock.Advance(TimeSpan.FromSeconds(3));
        first.Dispose();
        var second = await secondPending.WaitAsync(TimeSpan.FromSeconds(10));
        Check(resources.Snapshot.ContinuationAdmissions == 2);
        Check(resources.Snapshot.ContinuationWaitTime == TimeSpan.FromSeconds(3));
        Check(resources.Snapshot.MaxContinuationWaitTime == TimeSpan.FromSeconds(3));
        Check(resources.Snapshot.ContinuationHeldTime == TimeSpan.FromSeconds(3));

        using var cancellation = new CancellationTokenSource();
        var cancelled = resources.AcquireContinuationAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try
        {
            await cancelled.WaitAsync(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("Cancelled admission succeeded.");
        }
        catch (OperationCanceledException) { }
        second.Dispose();
        clock.Advance(TimeSpan.FromSeconds(7));
        first.Dispose();
        second.Dispose();
        var snapshot = resources.Snapshot;
        Check(snapshot.ContinuationAdmissions == 2);
        Check(snapshot.ContinuationWaitTime == TimeSpan.FromSeconds(3));
        Check(snapshot.MaxContinuationWaitTime == TimeSpan.FromSeconds(3));
        Check(snapshot.ContinuationHeldTime == TimeSpan.FromSeconds(8));
        Check(snapshot.ActiveContinuationRoots == 0);
    }

    [Test]
    public async Task ContinuationAdmissionAndTimingIgnorePassiveByteEstimates()
    {
        var clock = new FakeTimeProvider();
        using var resources = new RunResources(1, clock);
        var memory = await resources.ReserveAsync(9 * RunResources.GiB);
        var pending = resources.AcquireContinuationAsync();
        Check(pending.IsCompletedSuccessfully);
        clock.Advance(TimeSpan.FromSeconds(2));
        using var ticket = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Check(resources.Snapshot.ContinuationWaitTime == TimeSpan.Zero);
        Check(resources.Snapshot.MaxContinuationWaitTime == TimeSpan.Zero);
        Check(resources.Snapshot.ReservedBytes == 9 * RunResources.GiB);
        ticket.Dispose();
        memory.Dispose();
        Check(resources.Snapshot.ContinuationHeldTime == TimeSpan.FromSeconds(2));
        Check(resources.Snapshot.ReservedBytes == 0);
    }

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException(
                "Continuation timing differs from the manual clock."
            );
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref timestamp);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref timestamp, elapsed.Ticks);
    }

    private sealed class ThrowingClock(int failOnRead) : TimeProvider
    {
        private int reads;

        public override long GetTimestamp() =>
            Interlocked.Increment(ref reads) == failOnRead
                ? throw new InvalidOperationException("Clock failure.")
                : 0;
    }
}
