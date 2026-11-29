using SchaleImRunner.Execution;

namespace SchaleImRunner.Tests;

public class CpuSchedulerTests
{
    [Test]
    public async Task ConcurrentProducersExecuteEverySliceOnceAndWorkersStop()
    {
        var scheduler = new CpuScheduler(8, queueCapacity: 1);
        const int producers = 16;
        const int slicesPerProducer = 64;
        var executions = new int[producers * slicesPerProducer];
        try
        {
            await Task.WhenAll(
                    Enumerable
                        .Range(0, producers)
                        .Select(producer =>
                            Task.Run(async () =>
                            {
                                for (int slice = 0; slice < slicesPerProducer; slice++)
                                {
                                    int index = producer * slicesPerProducer + slice;
                                    int result = await scheduler.RunAsync(
                                        (_, _) =>
                                        {
                                            Interlocked.Increment(ref executions[index]);
                                            return index;
                                        }
                                    );
                                    Check(
                                        result == index,
                                        "A slice returned another submission's result."
                                    );
                                }
                            })
                        )
                )
                .WaitAsync(TimeSpan.FromSeconds(10));
            Check(executions.All(count => count == 1), "A slice was lost or executed twice.");
            Check(
                scheduler.Snapshot.CompletedSlices == executions.Length,
                "Completed slice count differs from submissions."
            );
        }
        finally
        {
            await scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task SlicesPublishOnlyAfterResetAndCannotWaitOnNestedWork()
    {
        await using var scheduler = new CpuScheduler(1, queueCapacity: 1);
        int value = await scheduler.RunAsync(
            (arena, _) =>
            {
                arena.Begin();
                arena.Reserve(1024);
                return 42;
            }
        );
        Check(
            value == 42 && scheduler.Snapshot.ActiveReservedBytes == 0,
            "Publication preceded reset."
        );
        Check(
            await scheduler.RunAsync(
                (arena, _) => arena.MaxBytes is null && arena.MaxStates is null
            ),
            "Default scheduler added a host stopping budget."
        );
        await Reject<InvalidOperationException>(() =>
            scheduler.RunAsync((_, _) => scheduler.RunAsync((_, _) => 1).GetAwaiter().GetResult())
        );
        await Reject<InvalidOperationException>(() =>
            scheduler.RunAsync<int>((_, _) => throw new InvalidOperationException("slice failure"))
        );
        Check(await scheduler.RunAsync((_, _) => 7) == 7, "A failed slice poisoned the pool.");
    }

    [Test]
    public async Task QueuedCancellationAndConcurrentDisposalSettleEverySubmission()
    {
        var scheduler = new CpuScheduler(1, queueCapacity: 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queuedCancellation = new CancellationTokenSource();
        var running = scheduler.RunAsync(
            (_, token) =>
            {
                started.SetResult();
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
                return 0;
            }
        );
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int executed = 0;
        var queued = scheduler.RunAsync(
            (_, _) => Interlocked.Increment(ref executed),
            queuedCancellation.Token
        );
        var waiting = scheduler.RunAsync((_, _) => Interlocked.Increment(ref executed));
        queuedCancellation.Cancel();
        await Task.WhenAll(scheduler.DisposeAsync().AsTask(), scheduler.DisposeAsync().AsTask())
            .WaitAsync(TimeSpan.FromSeconds(10));
        await Reject<OperationCanceledException>(() => running);
        await Reject<OperationCanceledException>(() => queued);
        await Reject<ObjectDisposedException>(() => waiting);
        Check(
            executed == 0 && scheduler.Snapshot.ActiveReservedBytes == 0,
            "Cancelled work executed or retained an arena."
        );
        await Reject<ObjectDisposedException>(() => scheduler.RunAsync((_, _) => 1));
    }

    [Test]
    public async Task SharedPoolEnforcesItsWorkerCeilingAcrossDifferentSliceBodies()
    {
        await using var scheduler = new CpuScheduler(2, queueCapacity: 1);
        using var release = new ManualResetEventSlim();
        var bothStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int active = 0;
        int peak = 0;
        int Body()
        {
            int n = Interlocked.Increment(ref active);
            int old;
            do
            {
                old = Volatile.Read(ref peak);
            } while (n > old && Interlocked.CompareExchange(ref peak, n, old) != old);
            if (n == 2)
                bothStarted.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException();
            Interlocked.Decrement(ref active);
            return n;
        }
        Task<int>[] work = new Task<int>[12];
        try
        {
            for (int i = 0; i < work.Length; i++)
                work[i] = scheduler.RunAsync((_, _) => Body());
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.Set();
        }
        await Task.WhenAll(work);
        Check(
            peak == 2
                && scheduler.Snapshot.PeakWorkers == 2
                && scheduler.Snapshot.CompletedSlices == 12,
            "CPU work escaped its shared pool."
        );
    }

    private static async Task Reject<T>(Func<Task> action)
        where T : Exception
    {
        try
        {
            await action().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
