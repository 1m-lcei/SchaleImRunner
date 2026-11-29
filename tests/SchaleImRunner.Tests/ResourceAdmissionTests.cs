using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class ResourceAdmissionTests
{
    [Test]
    public async Task PassiveReservationsAdmitBeyondFormerBudgetAndReleaseExactlyOnce()
    {
        using var resources = new RunResources();
        const long firstBytes = 9 * RunResources.GiB,
            secondBytes = 40 * RunResources.GiB;
        var firstAdmission = resources.ReserveAsync(firstBytes);
        Check(
            firstAdmission.IsCompletedSuccessfully,
            "Passive ownership waited for a byte budget."
        );
        using var first = await firstAdmission;
        var secondAdmission = resources.ReserveAsync(secondBytes);
        Check(
            secondAdmission.IsCompletedSuccessfully,
            "Ownership above the former budget was refused."
        );
        using var second = await secondAdmission;
        Check(
            resources.Snapshot.ReservedBytes == firstBytes + secondBytes
                && resources.Snapshot.Waiting == 0,
            "Passive ownership arithmetic differs."
        );
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert
            .That(async () => await resources.ReserveAsync(30, cancellation.Token))
            .Throws<OperationCanceledException>();
        first.Dispose();
        first.Dispose();
        Check(
            resources.Snapshot.ReservedBytes == secondBytes,
            "Ownership was returned more than once."
        );
        second.Dispose();
        Check(
            resources.Snapshot.ReservedBytes == 0
                && resources.Snapshot.Waiting == 0
                && resources.Snapshot.PeakReservedBytes == firstBytes + secondBytes,
            "Reservation was not returned exactly once."
        );
        using var representationBoundary = resources.Reserve(long.MaxValue);
        await Assert.That(() => resources.Reserve(1)).Throws<OverflowException>();
        Check(
            resources.Snapshot.ReservedBytes == long.MaxValue,
            "Overflow corrupted ownership accounting."
        );
    }

    [Test]
    public async Task ContinuationCountLimitsRootsAndDisposalWakesWaiters()
    {
        using var resources = new RunResources(maxContinuationRoots: 1);
        using var first = await resources.AcquireContinuationAsync();
        var queuedRoot = resources.AcquireContinuationAsync();
        var byteAdmission = resources.ReserveAsync(60 * RunResources.GiB);
        Check(
            !queuedRoot.IsCompleted
                && byteAdmission.IsCompletedSuccessfully
                && resources.Snapshot.ActiveContinuationRoots == 1,
            "Root count or passive ownership admission differs."
        );
        using var bytes = await byteAdmission;
        resources.Dispose();
        await Assert.That(async () => await queuedRoot).Throws<OperationCanceledException>();
        first.Dispose();
        bytes.Dispose();
        Check(
            resources.Snapshot.ReservedBytes == 0
                && resources.Snapshot.ActiveContinuationRoots == 0
                && resources.Snapshot.Waiting == 0,
            "Stopping did not return root resources."
        );
    }

    [Test]
    public async Task ContinuationRootsIgnoreByteOwnershipAndCancelledWaitersReleaseEverything()
    {
        using var resources = new RunResources(maxContinuationRoots: 2);
        using var bytes = resources.Reserve(20 * RunResources.GiB);
        using var first = await resources.AcquireContinuationAsync();
        using var second = await resources.AcquireContinuationAsync();
        using var cancellation = new CancellationTokenSource();
        var cancelled = resources.AcquireContinuationAsync(cancellation.Token);
        var stopped = resources.AcquireContinuationAsync();
        Check(
            resources.Snapshot.ReservedBytes == 20 * RunResources.GiB
                && resources.Snapshot.MaxContinuationRoots == 2
                && resources.Snapshot.ActiveContinuationRoots == 2
                && resources.Snapshot.PeakActiveContinuationRoots == 2
                && !cancelled.IsCompleted
                && !stopped.IsCompleted,
            "Continuation roots did not respect their count independently of byte ownership."
        );
        cancellation.Cancel();
        await Assert.That(async () => await cancelled).Throws<OperationCanceledException>();
        resources.Dispose();
        await Assert.That(async () => await stopped).Throws<OperationCanceledException>();
        first.Dispose();
        second.Dispose();
        bytes.Dispose();
        Check(
            resources.Snapshot.ReservedBytes == 0
                && resources.Snapshot.ActiveContinuationRoots == 0
                && resources.Snapshot.Waiting == 0
                && resources.Snapshot.ContinuationAdmissions == 2,
            "Cancellation or disposal leaked a root reservation."
        );
    }

    [Test]
    public async Task SharedBrokerSerializesL15WithoutReacquiringItsNestedP01Gate()
    {
        using var resources = new RunResources(maxContinuationRoots: 1);
        var broker = Broker(resources);
        try
        {
            var first = new Preset("admission-a"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
            var second = new Preset("admission-b"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
            var firstState = new PublicState(first, Cells.All & ~Cells.Rectangle(0, 0, 3, 3));
            var secondState = new PublicState(second, firstState.Opened);
            using var blocker = await resources.AcquireContinuationAsync();
            var a = new PolicyEvaluator(first, broker).EvaluateAsync(
                Policy.Prepare(
                    firstState,
                    PolicyMemory.Create(StrategyId.L15, firstState.Generation)
                )
            );
            var b = new PolicyEvaluator(second, broker).EvaluateAsync(
                Policy.Prepare(
                    secondState,
                    PolicyMemory.Create(StrategyId.L15, secondState.Generation)
                )
            );
            Check(
                !a.IsCompleted && !b.IsCompleted && resources.Snapshot.Waiting >= 2,
                "Preset evaluators bypassed the shared root gate."
            );
            blocker.Dispose();
            var selected = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(10));
            Check(
                selected.All(value => value.Cell == 11),
                "Partitioned L15/nested P01 changed the selected plan."
            );
            Check(
                resources.Snapshot.ActiveContinuationRoots == 0 && resources.Snapshot.Waiting == 0,
                "Root admission remained active after evaluation."
            );
        }
        finally
        {
            await broker.DisposeAsync();
        }
        Check(
            resources.Snapshot.ReservedBytes == 0,
            "Broker static reservations survived disposal."
        );
    }

    [Test]
    public async Task P01ReleasesTheOnlySubscriberWhileQueuedBehindL15()
    {
        using var resources = new RunResources(maxContinuationRoots: 1);
        await using var broker = Broker(resources);
        var preset = new Preset("mixed-admission"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
        var evaluator = new PolicyEvaluator(preset, broker);
        var square = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 3, 3));
        var asymmetric = new PublicState(preset, Cells.All & ~(Cells.Rectangle(0, 0, 2, 4) & ~2UL));

        using var blocker = await resources.AcquireContinuationAsync();
        var l15 = evaluator.EvaluateAsync(
            Policy.Prepare(square, PolicyMemory.Create(StrategyId.L15, square.Generation))
        );
        var p01 = evaluator.EvaluateAsync(
            Policy.Prepare(asymmetric, PolicyMemory.Create(StrategyId.P01, asymmetric.Generation))
        );
        Check(
            SpinWait.SpinUntil(() => resources.Snapshot.Waiting == 2, TimeSpan.FromSeconds(10)),
            "Both policies must queue for continuation admission."
        );
        Check(broker.Snapshot.OutstandingRequests == 0, "Queued P01 kept the only subscriber.");
        blocker.Dispose();

        var selected = await Task.WhenAll(l15, p01).WaitAsync(TimeSpan.FromSeconds(10));
        Check(
            selected.All(value => value.Cell == 11),
            "Mixed admission changed a policy decision."
        );
        Check(
            resources.Snapshot.ActiveContinuationRoots == 0
                && resources.Snapshot.Waiting == 0
                && broker.Snapshot.OutstandingRequests == 0,
            "Mixed evaluation retained a subscriber or continuation ticket."
        );
    }

    [Test]
    public async Task BrokerDisposalCancelsPolicyAdmissionAndPreservesBorrowedGlobalOwner()
    {
        using var resources = new RunResources(maxContinuationRoots: 1);
        var broker = Broker(resources);
        var preset = new Preset("cancel-admission"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 3, 3));
        using var occupied = resources.Reserve(9 * RunResources.GiB);
        using var blocker = await resources.AcquireContinuationAsync();
        var evaluation = new PolicyEvaluator(preset, broker).EvaluateAsync(
            Policy.Prepare(state, PolicyMemory.Create(StrategyId.L15, state.Generation))
        );
        await broker.DisposeAsync();
        await Assert
            .That(async () => await evaluation.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<OperationCanceledException>();
        blocker.Dispose();
        occupied.Dispose();
        using var usable = resources.Reserve(1);
        Check(
            resources.Snapshot.ReservedBytes == 1,
            "Borrowed resources were disposed with the broker."
        );
    }

    [Test]
    public async Task ConservativeFullPlanEstimatesDoNotBlockWorkersOrContinuationRoots()
    {
        const long MiB = 1024 * 1024;
        const int plannedGames = 7 * 7 * 10_000;
        long formerIndexEstimate = 128 * MiB + plannedGames * 8192L;
        long conservativeStartupEstimate = formerIndexEstimate + (2048 + 3392 + 32) * MiB;
        Check(
            plannedGames == 490_000 && conservativeStartupEstimate > 8 * RunResources.GiB,
            "Fixture no longer exceeds the former host budget."
        );
        using var resources = new RunResources(maxContinuationRoots: 2);
        var admission = resources.ReserveAsync(conservativeStartupEstimate);
        Check(admission.IsCompletedSuccessfully, "Full-plan ownership estimate was blocked.");
        using var ownership = await admission;
        await using var broker = Broker(resources);
        using var first = await resources
            .AcquireContinuationAsync()
            .WaitAsync(TimeSpan.FromSeconds(5));
        using var second = await resources
            .AcquireContinuationAsync()
            .WaitAsync(TimeSpan.FromSeconds(5));
        Check(
            resources.Snapshot.ActiveContinuationRoots == 2
                && resources.Snapshot.ReservedBytes == conservativeStartupEstimate,
            "Root admission consumed or depended on a byte budget."
        );
        Check(
            await broker.Scheduler.RunAsync(
                (arena, _) => arena.MaxBytes is null && arena.MaxStates is null
            ),
            "Broker added a default worker stopping budget."
        );
    }

    private static ObservationBroker Broker(RunResources resources) =>
        new(
            new ObservationKernel(),
            NullLogger<ObservationBroker>.Instance,
            TimeProvider.System,
            new()
            {
                Workers = 1,
                MaxSubscribers = 1,
                CacheBytes = 0,
            },
            resources
        );

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
