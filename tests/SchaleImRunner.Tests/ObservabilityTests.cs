using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SchaleImRunner.Cuda;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;
using ZLogger;

namespace SchaleImRunner.Tests;

public class ObservabilityTests
{
    [Test]
    public async Task ConsoleFiltersDetailedLogsBeforeFormattingButKeepsProgressAndFailures()
    {
        await using var services = new ServiceCollection()
            .AddRunnerServices()
            .BuildServiceProvider();
        var factory = services.GetRequiredService<ILoggerFactory>();
        foreach (
            string category in new[]
            {
                typeof(EventJournal).FullName!,
                typeof(BoardStore).FullName!,
                typeof(SamplerFactory).FullName!,
                "SchaleImRunner.Cuda.CudaOwner",
            }
        )
        {
            var logger = factory.CreateLogger(category);
            await Assert.That(logger.IsEnabled(LogLevel.Information)).IsFalse();
            await Assert.That(logger.IsEnabled(LogLevel.Warning)).IsTrue();
            await Assert.That(logger.IsEnabled(LogLevel.Error)).IsTrue();
        }
        foreach (
            string category in new[]
            {
                typeof(RunCoordinator).FullName!,
                typeof(RunnerCommands).FullName!,
                "Program",
                "Acceptance",
            }
        )
        {
            var logger = factory.CreateLogger(category);
            await Assert.That(logger.IsEnabled(LogLevel.Information)).IsTrue();
            await Assert.That(logger.IsEnabled(LogLevel.Debug)).IsFalse();
        }
    }

    [Test]
    public async Task DiUsesTheSuppliedClockForZLoggerAndOperationDurations()
    {
        var clock = new TestClock();
        var samplerLog = new RecordingLogger<SamplerFactory>();
        var storeLog = new RecordingLogger<BoardStore>();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddRunnerServices();
        services.AddSingleton<ILogger<SamplerFactory>>(samplerLog);
        services.AddSingleton<ILogger<BoardStore>>(storeLog);
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        await Assert
            .That(ReferenceEquals(provider.GetRequiredService<TimeProvider>(), clock))
            .IsTrue();
        provider
            .GetRequiredService<ILogger<RunnerCommands>>()
            .ZLogInformation($"Injected clock probe.");
        await Assert.That(clock.UtcReads > 0).IsTrue();

        var preset = new Preset("clock"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));
        var sampler = provider.GetRequiredService<SamplerFactory>().Create(preset);
        await using (
            var broker = provider
                .GetRequiredService<ObservationBrokerFactory>()
                .Create(new() { Workers = 1, CacheBytes = 0 })
        )
        {
            using var lease = await broker.RequestAsync(new PublicState(preset));
            await Assert.That(lease.Bundle.Parent.Total).IsEqualTo((UInt128)45);
        }
        await Assert
            .That(samplerLog.Entries.Single().Message.Contains("elapsedMilliseconds=25"))
            .IsTrue();
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        var plan = new BoardPlan(1, [preset], 1);
        var factory = provider.GetRequiredService<BoardStoreFactory>();
        try
        {
            using (var store = factory.Create(path, plan, [sampler]))
            {
                UInt128 rank = plan.DrawRank(0, 0, sampler.Total);
                store.Append(0, 0, rank, sampler.Unrank(rank));
                await Assert.That(storeLog.Entries.Count).IsEqualTo(1);
                store.Commit();
                await Assert.That(storeLog.Entries.Count).IsEqualTo(2);
            }
            using (var resumed = factory.Resume(path, plan, [sampler]))
                await Assert.That(resumed.Count).IsEqualTo(1);
            await Assert.That(storeLog.Entries.Count).IsEqualTo(3);
            foreach (var entry in storeLog.Entries)
                await Assert.That(entry.Message.Contains("elapsedMilliseconds=25")).IsTrue();
            storeLog.Entries.Clear();
            await Assert
                .That(() => factory.Resume(path, new BoardPlan(2, [preset], 1), [sampler]))
                .Throws<InvalidDataException>();
            await Assert.That(storeLog.Entries.Single().Level).IsEqualTo(LogLevel.Error);
            await Assert.That(storeLog.Entries.Single().Exception is InvalidDataException).IsTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task CancellationAndLimitsRemainDistinctFromFailureLogs()
    {
        var log = new RecordingLogger<SamplerFactory>();
        var factory = new SamplerFactory(log, new TestClock());
        var preset = new Preset("limited"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        await Assert
            .That(() => factory.Create(preset, cancellationToken: new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Information);
        log.Entries.Clear();
        await Assert
            .That(() => factory.Create(preset, maxStates: 1))
            .Throws<SamplerLimitException>();
        await Assert.That(log.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(log.Entries.Single().Exception is SamplerLimitException).IsTrue();
    }

    [Test]
    public async Task ImpossibleObservationDoesNotLogABackendFailure()
    {
        var log = new RecordingLogger<ObservationBroker>();
        var preset = new Preset("impossible"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        await using var broker = new ObservationBroker(
            new ObservationKernel(),
            log,
            TimeProvider.System,
            new() { Workers = 1 }
        );
        await Assert
            .That(async () => await broker.RequestAsync(new PublicState(preset, Cells.All)))
            .Throws<InconsistentPublicStateException>();
        await Assert.That(log.Entries.Any(entry => entry.Level >= LogLevel.Warning)).IsFalse();
    }

    [Test]
    public async Task RunStopLogRetainsTheDiagnosticError()
    {
        var log = new RecordingLogger<RunCoordinator>();
        var services = new ServiceCollection().AddRunnerServices();
        services.AddSingleton<ILogger<RunCoordinator>>(log);
        using var provider = services.BuildServiceProvider();
        string directory = Path.Combine(Path.GetTempPath(), "SchaleLog-" + Guid.NewGuid());
        var preset = new Preset("limit-log"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        try
        {
            var outcome = await provider
                .GetRequiredService<RunCoordinator>()
                .ExecuteAsync(
                    directory,
                    new RunPlan(1, [preset], [StrategyId.P01], 1),
                    cancellationToken: new(true)
                );
            await Assert.That(outcome.Status).IsEqualTo(RunStatus.Incomplete);
            await Assert.That(outcome.Error).IsNotNull();
            await Assert
                .That(log.Entries.Last().Message.Contains("error=" + outcome.Error))
                .IsTrue();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task CliLogsPreparationFailureAndCancellationAtTheirStderrLevels()
    {
        var log = new RecordingLogger<RunnerCommands>();
        using var provider = new ServiceCollection()
            .AddRunnerServices()
            .AddSingleton<ILogger<RunnerCommands>>(log)
            .BuildServiceProvider();
        var cli = ActivatorUtilities.CreateInstance<RunnerCommands>(provider);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string missing = Path.Combine(directory.FullName, "missing-books");
            int exit = await cli.Run(
                Path.Combine(directory.FullName, "failed"),
                1,
                1,
                "PS10",
                "G10",
                openingBooks: missing,
                processMemoryGib: 0
            );
            await Assert.That(exit).IsEqualTo(1);
            var failure = log.Entries.Single(entry => entry.Level == LogLevel.Error);
            await Assert.That(failure.Message).Contains("reason=Storage");
            await Assert.That(failure.Message).Contains(missing);

            string cancelled = Path.Combine(directory.FullName, "cancelled");
            exit = await cli.Run(
                cancelled,
                1,
                1,
                "PS10",
                "G10",
                processMemoryGib: 0,
                cancellationToken: new(true)
            );
            await Assert.That(exit).IsEqualTo(2);
            var warning = log.Entries.Single(entry => entry.Level == LogLevel.Warning);
            await Assert.That(warning.Message).Contains("reason=Cancelled");
            await Assert.That(File.Exists(Path.Combine(cancelled, "plan.json"))).IsTrue();
            await Assert.That(Directory.GetFiles(cancelled, "report*")).IsEmpty();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task UnavailableDeviceWarnsOnceAndCountsEachAffectedRequest()
    {
        var log = new RecordingLogger<CudaOwner>();
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        await using var owner = new CudaOwner(
            resources,
            scheduler,
            log,
            TimeProvider.System,
            200,
            () => throw new CudaUnavailableException("driver unavailable"),
            _ => throw new InvalidOperationException()
        );
        var state = new PublicState(Presets.Get("PS18"u8));
        await owner.EvaluateRawAsync(state);
        long slices = scheduler.Snapshot.CompletedSlices;
        await Assert.That(await owner.TryEvaluateAsync(state)).IsNull();
        await Assert.That(scheduler.Snapshot.CompletedSlices).IsEqualTo(slices);
        await Assert.That(owner.Snapshot.UnavailableRequests).IsEqualTo(2L);
        await Assert
            .That(log.Entries.Single(entry => entry.Level == LogLevel.Warning).Message)
            .Contains("driver unavailable");
    }

    private sealed class TestClock : TimeProvider
    {
        private long timestamp;
        public int UtcReads { get; private set; }
        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Interlocked.Add(ref timestamp, 25);

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow()
        {
            UtcReads++;
            return new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(
            LogLevel level,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add((level, formatter(state, exception), exception));
    }
}
