using System.Text;
using Microsoft.Extensions.Logging;
using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;
using ZLogger;

namespace SchaleImRunner;

public sealed class RunnerCommands(
    RunCoordinator runner,
    OpeningBookGenerator books,
    TimeProvider clock,
    ILogger<RunnerCommands> logger
)
{
    /// <summary>Regenerate reports from saved per-board results without replay or GPU initialization.</summary>
    public int Report(string directory, int processMemoryGib = WindowsProcessLimit.DefaultGiB)
    {
        using var memoryLimit = InstallMemoryLimit(processMemoryGib);
        string reportPath = RunResultStore.Regenerate(directory);
        logger.ZLogInformation($"Report generated path={reportPath}.");
        return 0;
    }

    /// <summary>Regenerate and verify every native opening book in a directory.</summary>
    public async Task<int> VerifyBooks(
        string directory,
        int processMemoryGib = WindowsProcessLimit.DefaultGiB,
        CancellationToken cancellationToken = default
    )
    {
        using var memoryLimit = InstallMemoryLimit(processMemoryGib);
        foreach (var (path, book) in OpeningBookCatalog.LoadForVerification(directory))
        {
            await books.VerifyAsync(book, cancellationToken);
            logger.ZLogInformation($"event={"BookVerified":@Event} Verified {path:@path}");
        }
        return 0;
    }

    /// <summary>Generate public-state P01/C06/L08/G10 opening books without sampling hidden boards.</summary>
    public async Task<int> GenerateBooks(
        string directory,
        string presets = Presets.DefaultIds,
        string strategies = "P01,C06,L08,G10",
        int depth = 4,
        int? maxEntries = null,
        int processMemoryGib = WindowsProcessLimit.DefaultGiB,
        CancellationToken cancellationToken = default
    )
    {
        using var memoryLimit = InstallMemoryLimit(processMemoryGib);
        foreach (var preset in Presets.Select(presets))
        foreach (var strategy in StrategyDefinitions.Select(strategies))
        {
            var book = await books.GenerateAsync(
                preset,
                strategy,
                depth,
                maxEntries,
                cancellationToken
            );
            string path = Path.Combine(
                directory,
                $"{Encoding.UTF8.GetString(preset.Id)}-{strategy}-d{depth}.book.json"
            );
            book.Save(path);
            logger.ZLogInformation(
                $"{path}: {book.EntryCount} entries SHA256={Encoding.UTF8.GetString(book.Hash)}"
            );
        }
        return 0;
    }

    /// <summary>Create and execute a fixed board/strategy run.</summary>
    public Task<int> Run(
        string directory,
        ulong seed,
        int boards,
        string presets = Presets.DefaultIds,
        string strategies = StrategyDefinitions.DefaultIds,
        int workers = 8,
        string device = "cpu",
        int activeGames = 64,
        int continuationRoots = 2,
        int timeLimitSeconds = 0,
        string? openingBooks = null,
        int processMemoryGib = WindowsProcessLimit.DefaultGiB,
        CancellationToken cancellationToken = default
    ) =>
        Invoke(
            () =>
            {
                var plan = new RunPlan(
                    seed,
                    Presets.Select(presets),
                    StrategyDefinitions.Select(strategies),
                    boards
                );
                return runner.ExecuteAsync(
                    directory,
                    plan,
                    Options(
                        workers,
                        activeGames,
                        continuationRoots,
                        timeLimitSeconds,
                        device,
                        openingBooks
                    ),
                    cancellationToken: cancellationToken
                );
            },
            processMemoryGib
        );

    /// <summary>Continue the saved plan from its durable journal prefix.</summary>
    public Task<int> Resume(
        string directory,
        int workers = 8,
        string device = "cpu",
        int activeGames = 64,
        int continuationRoots = 2,
        int timeLimitSeconds = 0,
        string? openingBooks = null,
        int processMemoryGib = WindowsProcessLimit.DefaultGiB,
        CancellationToken cancellationToken = default
    ) =>
        Invoke(
            () =>
                runner.ExecuteAsync(
                    directory,
                    RunPlan.Read(Path.Combine(directory, "plan.json")),
                    Options(
                        workers,
                        activeGames,
                        continuationRoots,
                        timeLimitSeconds,
                        device,
                        openingBooks
                    ),
                    resume: true,
                    cancellationToken: cancellationToken
                ),
            processMemoryGib
        );

    /// <summary>Replay and verify saved events and policy selections without continuing games.</summary>
    public Task<int> Verify(
        string directory,
        int workers = 8,
        string device = "cpu",
        int continuationRoots = 2,
        int timeLimitSeconds = 0,
        string? openingBooks = null,
        int processMemoryGib = WindowsProcessLimit.DefaultGiB,
        string? exportTables = null,
        CancellationToken cancellationToken = default
    ) =>
        Invoke(
            () =>
                runner.VerifyAsync(
                    directory,
                    Options(
                        workers,
                        1,
                        continuationRoots,
                        timeLimitSeconds,
                        device,
                        openingBooks
                    ) with
                    {
                        VerifySelections = true,
                        ExportTablesDirectory = exportTables,
                    },
                    cancellationToken
                ),
            processMemoryGib
        );

    private async Task<int> Invoke(Func<Task<RunOutcome>> operation, int processMemoryGib)
    {
        long start = clock.GetTimestamp();
        try
        {
            using var memoryLimit = InstallMemoryLimit(processMemoryGib);
            var result = await operation().ConfigureAwait(false);
            LogLevel level = result.Status switch
            {
                RunStatus.Succeeded => LogLevel.Information,
                RunStatus.Incomplete => LogLevel.Warning,
                _ => LogLevel.Error,
            };
            logger.ZLog(
                level,
                $"CLI completed status={result.Status} reason={result.Reason} reportPath={result.ReportPath} error={result.Error} elapsedMilliseconds={clock.GetElapsedTime(start).TotalMilliseconds}."
            );
            return result.Status switch
            {
                RunStatus.Succeeded => 0,
                RunStatus.Incomplete => 2,
                _ => 1,
            };
        }
        catch (OperationCanceledException)
        {
            logger.ZLogWarning(
                $"CLI canceled elapsedMilliseconds={clock.GetElapsedTime(start).TotalMilliseconds}."
            );
            return 2;
        }
        catch (Exception error)
        {
            logger.ZLogError(
                error,
                $"CLI failed elapsedMilliseconds={clock.GetElapsedTime(start).TotalMilliseconds}."
            );
            return 1;
        }
    }

    private WindowsProcessLimit? InstallMemoryLimit(int gib)
    {
        var limit = WindowsProcessLimit.InstallGiB(gib);
        logger.ZLogInformation(
            $"Windows process commit ceiling: requestedGiB={gib}, applied={limit is not null}."
        );
        return limit;
    }

    private static RunOptions Options(
        int workers,
        int activeGames,
        int continuationRoots,
        int timeLimitSeconds,
        string device,
        string? openingBooks
    ) =>
        new()
        {
            Device = device switch
            {
                "cpu" => RunDevice.Cpu,
                "cuda" => RunDevice.Cuda,
                _ => throw new ArgumentException("Device must be cpu or cuda.", nameof(device)),
            },
            OpeningBookDirectory = openingBooks,
            Workers = workers,
            ActiveGames = activeGames,
            ContinuationRoots = continuationRoots,
            TimeLimit = timeLimitSeconds == 0 ? null : TimeSpan.FromSeconds(timeLimitSeconds),
        };
}
