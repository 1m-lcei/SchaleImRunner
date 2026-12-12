using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;
using ZLogger;

await using var services = new ServiceCollection().AddRunnerServices().BuildServiceProvider();
var logger = services.GetRequiredService<ILogger<Acceptance>>();

try
{
    if (args is ["--help"])
    {
        logger.ZLogInformation(
            $"Acceptance for every preset and default strategy: [--output <directory>] [--seed <uint64> (default 1)] [--process-memory-gib <0..24> (default {WindowsProcessLimit.DefaultGiB})]."
        );
        return 0;
    }
    return await new Acceptance(services, logger).Run(args);
}
catch (Exception error)
{
    logger.ZLogError(error, $"Acceptance failed.");
    return 1;
}

internal sealed class Acceptance(IServiceProvider services, ILogger<Acceptance> logger)
{
    private const string ProtocolFormat = "schaleim-acceptance-protocol/v1";
    private const string Books = "data/opening-books/depth4";

    // Keep the generated protocol artifacts byte-stable across operating systems.
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        NewLine = "\r\n",
    };
    private static readonly object Build = new
    {
        RunnerAssemblySha256 = HashFile(typeof(RunCoordinator).Assembly.Location),
        AcceptanceAssemblySha256 = HashFile(typeof(Acceptance).Assembly.Location),
        Runtime = RuntimeInformation.FrameworkDescription,
        OperatingSystem = RuntimeInformation.OSDescription,
        Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    };
    private static readonly RunOptions Limits = new()
    {
        Workers = 8,
        ActiveGames = 64,
        ContinuationRoots = 2,
        CacheBytes = 256L << 20,
        TimeLimit = TimeSpan.FromSeconds(300),
    };

    private static readonly (string Name, RunOptions Options)[] Arms =
    [
        ("cpu8", Limits),
        (
            "cpu1-reverse-resume",
            Limits with
            {
                Workers = 1,
                OpeningBookDirectory = Books,
                ReverseOrder = true,
                CacheBytes = 0,
                CheckpointEvents = 1,
            }
        ),
        ("cuda8", Limits with { Device = RunDevice.Cuda, OpeningBookDirectory = Books }),
    ];

    public async Task<int> Run(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string? outputArgument = null;
        ulong? requestedSeed = null;
        int processMemoryGiB = WindowsProcessLimit.DefaultGiB;
        bool memorySpecified = false;
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length)
                throw new ArgumentException("Expected a value after the acceptance option.");
            if (args[i] == "--output" && outputArgument is null)
                outputArgument = args[i + 1];
            else if (args[i] == "--seed" && requestedSeed is null)
                requestedSeed = ulong.Parse(
                    args[i + 1],
                    System.Globalization.CultureInfo.InvariantCulture
                );
            else if (args[i] == "--process-memory-gib" && !memorySpecified)
            {
                processMemoryGiB = int.Parse(
                    args[i + 1],
                    System.Globalization.CultureInfo.InvariantCulture
                );
                memorySpecified = true;
            }
            else
                throw new ArgumentException("Unknown or duplicate acceptance option.");
        }
        using var memoryLimit = WindowsProcessLimit.InstallGiB(processMemoryGiB);
        string output = Path.GetFullPath(
            outputArgument
                ?? Path.Combine("artifacts", "acceptance-" + Guid.NewGuid().ToString("N"))
        );
        Directory.CreateDirectory(output);
        using var runLock = new FileStream(
            Path.Combine(output, "acceptance.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
        string protocolPath = Path.Combine(output, "protocol.json");
        ulong seed = requestedSeed ?? 1;
        Guid runId = Guid.NewGuid();
        if (File.Exists(protocolPath))
        {
            using var previous = JsonDocument.Parse(File.ReadAllBytes(protocolPath));
            var saved = previous.RootElement;
            if (saved.GetProperty("Format").GetString() != ProtocolFormat)
                throw new InvalidDataException(
                    "The output directory contains a different acceptance protocol."
                );
            seed = requestedSeed ?? saved.GetProperty("Seed").GetUInt64();
            runId = saved.GetProperty("RunId").GetGuid();
        }
        var plan = new RunPlan(seed, Presets.All, StrategyDefinitions.Main, 1, runId);
        byte[] protocol = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                Format = ProtocolFormat,
                Seed = seed,
                plan.RunId,
                plan.BoardsPerPreset,
                plan.PlannedGames,
                Build,
                Presets = plan.Presets.Select(p => Encoding.UTF8.GetString(p.Id)).ToArray(),
                Strategies = plan
                    .Strategies.Select(s => Encoding.UTF8.GetString(StrategyDefinitions.Name(s)))
                    .ToArray(),
                SemanticId = Encoding.UTF8.GetString(plan.SemanticId),
                PlanIdentity = Convert.ToHexString(plan.Identity),
                Caps = new
                {
                    ProcessMemoryGiB = processMemoryGiB,
                    WindowsProcessLimitApplied = memoryLimit is not null,
                    Limits.ContinuationRoots,
                    Limits.CacheBytes,
                    SegmentSeconds = 300,
                },
                OpeningBooks = Directory
                    .GetFiles(Books, "*.book.json")
                    .Order(StringComparer.Ordinal)
                    .Select(path => new { File = Path.GetFileName(path), Sha256 = HashFile(path) }),
                Arms = Arms.Select(arm => new
                {
                    arm.Name,
                    arm.Options.Workers,
                    arm.Options.ReverseOrder,
                    arm.Options.CacheBytes,
                    arm.Options.CheckpointEvents,
                    Device = arm.Options.Device.ToString(),
                    arm.Options.OpeningBookDirectory,
                }),
                Interruption = "Cancel after committing a non-recovery L06 discovery or L15 retained-order miss. Validate the saved prefix and resume the same plan.",
                Verification = "Recompute all CPU8 selections without opening books on each invocation. Compare the complete logical event sequence for each game across all arms.",
            },
            Json
        );
        if (File.Exists(protocolPath))
        {
            if (!File.ReadAllBytes(protocolPath).AsSpan().SequenceEqual(protocol))
                throw new InvalidDataException("Existing acceptance protocol differs.");
        }
        else
        {
            if (
                Directory
                    .EnumerateFileSystemEntries(output)
                    .Any(p => Path.GetFileName(p) != "acceptance.lock")
            )
                throw new InvalidDataException(
                    "An existing output without this protocol cannot be adopted."
                );
            WriteCommittedNew(protocolPath, protocol);
        }
        using var stopping = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stopping.Cancel();
        };
        Console.CancelKeyPress += cancel;
        var summaries = new List<object>();
        try
        {
            var runner = services.GetRequiredService<RunCoordinator>();
            var clock = services.GetRequiredService<TimeProvider>();
            var journals = services.GetRequiredService<EventJournalFactory>();
            Dictionary<GameKey, List<RunEvent>>? baseline = null;
            JsonElement? baselineReport = null;
            byte[]? baselineQuality = null;
            foreach (var (arm, settings) in Arms)
            {
                string directory = Path.Combine(output, arm);
                var options = settings;
                bool resume = File.Exists(Path.Combine(directory, "plan.json"));
                if (
                    resume
                    && !RunPlan
                        .Read(Path.Combine(directory, "plan.json"))
                        .Identity.SequenceEqual(plan.Identity)
                )
                    throw new InvalidDataException("Saved arm plan differs.");
                Directory.CreateDirectory(directory);
                var cancelled = settings.ReverseOrder
                    ? FindCancelledAttempt(journals, directory, plan)
                    : null;
                bool forceInterruption = settings.ReverseOrder && cancelled is null;
                Guid attemptId = Guid.NewGuid();
                string proofPath = Path.Combine(
                    directory,
                    "interruption-" + attemptId.ToString("N") + ".json"
                );
                using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(
                    stopping.Token
                );
                int triggered = 0;
                if (forceInterruption)
                    options = options with
                    {
                        EventCommitted = value =>
                        {
                            if (
                                !IsInterruption(value)
                                || Interlocked.CompareExchange(ref triggered, 1, 0) != 0
                            )
                                return;
                            WriteCommittedNew(
                                proofPath,
                                JsonSerializer.SerializeToUtf8Bytes(
                                    new
                                    {
                                        Format = "schaleim-acceptance-interruption/v1",
                                        Arm = arm,
                                        AttemptId = attemptId,
                                        value.Segment,
                                        PlanIdentity = Convert.ToHexString(plan.Identity),
                                        CommittedRecord = Convert.ToBase64String(
                                            RunEvents.Encode(value)
                                        ),
                                        value.Key,
                                        value.Generation,
                                        value.Cell,
                                        value.IsRecovery,
                                        Discovery = value.Revealed is not null,
                                        RetainedOrder = value.DraftOrder.ToArray(),
                                    },
                                    Json
                                )
                            );
                            Progress("CommittedInterruption", arm, value.Key);
                            interrupted.Cancel();
                        },
                    };
                Progress(
                    "ArmStarting",
                    arm,
                    new
                    {
                        options.Workers,
                        options.Device,
                        resume,
                        forceInterruption,
                    }
                );
                var outcome = await Observe(
                    clock,
                    arm,
                    "execute",
                    runner.ExecuteAsync(directory, plan, options, resume, interrupted.Token)
                );
                SaveAttempt(
                    directory,
                    plan.RunId,
                    cancelled is null ? "execute" : "resume",
                    outcome,
                    attemptId,
                    cancelled?.AttemptId
                );
                if (
                    forceInterruption
                    && triggered != 0
                    && outcome.Status == RunStatus.Incomplete
                    && outcome.Reason == RunStopReason.Cancelled
                    && !stopping.IsCancellationRequested
                )
                {
                    RequireCleanup(outcome);
                    cancelled =
                        FindCancelledAttempt(journals, directory, plan)
                        ?? throw new InvalidDataException(
                            "The canceled attempt has no committed interruption evidence."
                        );
                    Progress("ResumingCommittedPrefix", arm, null);
                    outcome = await Observe(
                        clock,
                        arm,
                        "resume",
                        runner.ExecuteAsync(
                            directory,
                            plan,
                            options with
                            {
                                EventCommitted = null,
                            },
                            resume: true,
                            stopping.Token
                        )
                    );
                    SaveAttempt(
                        directory,
                        plan.RunId,
                        "resume",
                        outcome,
                        resumeOfAttempt: cancelled.AttemptId
                    );
                }
                if (outcome.Status != RunStatus.Succeeded)
                {
                    summaries.Add(
                        new
                        {
                            Arm = arm,
                            Status = outcome.Status.ToString(),
                            Reason = outcome.Reason.ToString(),
                            outcome.Error,
                            outcome.ReportPath,
                            outcome.Cleanup,
                        }
                    );
                    Summary(output, plan, outcome.Status.ToString(), summaries);
                    return outcome.Status == RunStatus.Incomplete ? 2 : 1;
                }
                RequireCleanup(outcome);
                var events = ReadEvents(journals, directory, plan);
                bool interruptedAndResumed =
                    settings.ReverseOrder && ValidateResumedInterruption(journals, directory, plan);
                RequireTerminals(plan, events);
                using var reportDocument = JsonDocument.Parse(
                    File.ReadAllBytes(Path.Combine(directory, "report.json"))
                );
                var report = reportDocument.RootElement.Clone();
                byte[] quality = QualityPresets(report);
                if (
                    report.GetProperty("completedGames").GetInt32() != plan.PlannedGames
                    || report.GetProperty("plannedGames").GetInt32() != plan.PlannedGames
                    || report.GetProperty("provisional").GetBoolean()
                )
                    throw new InvalidDataException("The arm report is not complete.");
                if (baseline is null)
                {
                    baseline = events;
                    baselineReport = report;
                    baselineQuality = quality;
                }
                else
                {
                    Compare(baseline, events);
                    foreach (
                        string field in new[] { "semanticId", "boardCommitHash", "logicalDigest" }
                    )
                        if (
                            baselineReport!.Value.GetProperty(field).GetRawText()
                            != report.GetProperty(field).GetRawText()
                        )
                            throw new InvalidDataException("Arm report mismatch: " + field);
                    if (!quality.AsSpan().SequenceEqual(baselineQuality))
                        throw new InvalidDataException("Arm report mismatch: preset quality.");
                }
                if (arm == Arms[0].Name)
                {
                    var verified = await Observe(
                        clock,
                        arm,
                        "verify-selections",
                        runner.VerifyAsync(directory, Limits, stopping.Token)
                    );
                    SaveAttempt(directory, plan.RunId, "verify-selections", verified);
                    if (verified.Status != RunStatus.Succeeded)
                    {
                        summaries.Add(
                            new
                            {
                                Arm = arm,
                                Stage = "verify-selections",
                                Status = verified.Status.ToString(),
                                Reason = verified.Reason.ToString(),
                                verified.Error,
                                verified.Cleanup,
                            }
                        );
                        Summary(output, plan, verified.Status.ToString(), summaries);
                        return verified.Status == RunStatus.Incomplete ? 2 : 1;
                    }
                    RequireCleanup(verified);
                }
                long gpuExecutions = RecordedCudaExecutions(directory);
                summaries.Add(
                    new
                    {
                        Arm = arm,
                        Status = "Succeeded",
                        CompletedGames = events.Count,
                        LogicalDigest = report.GetProperty("logicalDigest").GetString(),
                        BoardCommitHash = report.GetProperty("boardCommitHash").GetString(),
                        SemanticId = report.GetProperty("semanticId").GetString(),
                        CudaExecutions = gpuExecutions,
                        GpuUse = settings.Device != RunDevice.Cuda ? "NotRequested"
                        : gpuExecutions > 0 ? "Observed"
                        : "CpuFallbackOnly",
                        ActualGpuExecutionObserved = settings.Device == RunDevice.Cuda
                            && gpuExecutions > 0,
                        InterruptedAndResumed = interruptedAndResumed,
                        outcome.Cleanup,
                        QualitySha256 = Convert.ToHexString(SHA256.HashData(quality)),
                        outcome.WallTime,
                        outcome.PeakReservedBytes,
                    }
                );
                Summary(output, plan, "Running", summaries);
                Progress(
                    "ArmVerified",
                    arm,
                    new { CompletedGames = events.Count, CudaExecutions = gpuExecutions }
                );
            }
            Summary(output, plan, "Passed", summaries);
            Progress("AcceptancePassed", output, new { plan.PlannedGames, Arms = Arms.Length });
            return 0;
        }
        catch (Exception error)
        {
            summaries.Add(new { Error = error.ToString() });
            Summary(output, plan, "Failed", summaries);
            logger.ZLogError(error, $"Acceptance failed output={output}.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private async Task<RunOutcome> Observe(
        TimeProvider clock,
        string arm,
        string stage,
        Task<RunOutcome> operation
    )
    {
        long started = clock.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), clock);
        while (!operation.IsCompleted)
        {
            var tick = timer.WaitForNextTickAsync().AsTask();
            if (await Task.WhenAny(operation, tick) == operation)
                break;
            await tick;
            Progress(
                "Progress",
                arm,
                new { Stage = stage, ElapsedSeconds = clock.GetElapsedTime(started).TotalSeconds }
            );
        }
        var outcome = await operation;
        Progress(
            "SegmentFinished",
            arm,
            new
            {
                Stage = stage,
                Status = outcome.Status.ToString(),
                Reason = outcome.Reason.ToString(),
                outcome.Error,
                DiagnosticWallSeconds = outcome.WallTime.TotalSeconds,
                outcome.Cleanup,
            }
        );
        return outcome;
    }

    private static void RequireCleanup(RunOutcome outcome)
    {
        if (outcome.Cleanup is not { IsClear: true } || outcome.ReservedBytesAtExit != 0)
            throw new InvalidDataException(
                "Run owners did not release all logical work and capacity."
            );
    }

    private static bool IsInterruption(RunEvent value) =>
        value.Kind == RunEventKind.CellOpened
        && !value.IsRecovery
        && (
            value.Key.Strategy == StrategyId.L06 && value.Revealed is not null
            || value.Key.Strategy == StrategyId.L15
                && value.Revealed is null
                && !value.DraftOrder.IsEmpty
        );

    private static byte[] Logical(RunEvent value)
    {
        byte[] bytes = RunEvents.Encode(value);
        bytes.AsSpan(12, 16).Clear();
        return bytes;
    }

    private static Dictionary<GameKey, List<RunEvent>> ReadEvents(
        EventJournalFactory factory,
        string directory,
        RunPlan plan
    )
    {
        using var journal = factory.Resume(Path.Combine(directory, "events.bin"), plan.Identity);
        var result = new Dictionary<GameKey, List<RunEvent>>();
        foreach (byte[] record in journal.ReadCommitted())
        {
            var value = RunEvents.Decode(record);
            if (
                value.Kind
                is not (
                    RunEventKind.GameStarted
                    or RunEventKind.CellOpened
                    or RunEventKind.GameTerminal
                )
            )
                continue;
            if (!result.TryGetValue(value.Key, out var game))
                result.Add(value.Key, game = []);
            game.Add(value);
        }
        return result;
    }

    private static void RequireTerminals(RunPlan plan, Dictionary<GameKey, List<RunEvent>> events)
    {
        if (events.Count != plan.PlannedGames)
            throw new InvalidDataException("Not every GameKey is present.");
        for (int p = 0; p < plan.Presets.Length; p++)
            foreach (var strategy in plan.Strategies)
            {
                var key = new GameKey(p, 0, strategy);
                if (
                    !events.TryGetValue(key, out var game)
                    || game[0].Kind != RunEventKind.GameStarted
                    || game[^1].Kind != RunEventKind.GameTerminal
                    || game.Count(v => v.Kind == RunEventKind.GameTerminal) != 1
                )
                    throw new InvalidDataException("Missing or duplicate terminal event.");
            }
    }

    private sealed record CancelledAttempt(
        Guid AttemptId,
        int Sequence,
        Guid Segment,
        int StopIndex
    );

    private static List<RunEvent> RawEvents(
        EventJournalFactory factory,
        string directory,
        RunPlan plan
    )
    {
        string path = Path.Combine(directory, "events.bin");
        if (!File.Exists(path))
            return [];
        using var journal = factory.Resume(path, plan.Identity);
        return journal.ReadCommitted().Select(record => RunEvents.Decode(record)).ToList();
    }

    private static JsonElement[] Attempts(string directory, Guid runId) =>
        Directory
            .EnumerateFiles(directory, "attempt-*.json")
            .Select(path =>
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                if (document.RootElement.GetProperty("RunId").GetGuid() != runId)
                    throw new InvalidDataException("Attempt run identity differs.");
                return document.RootElement.Clone();
            })
            .ToArray();

    private static CancelledAttempt? FindCancelledAttempt(
        EventJournalFactory factory,
        string directory,
        RunPlan plan
    )
    {
        var attempts = Attempts(directory, plan.RunId);
        var events = RawEvents(factory, directory, plan);
        foreach (string path in Directory.EnumerateFiles(directory, "interruption-*.json"))
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var proof = document.RootElement;
            if (proof.GetProperty("PlanIdentity").GetString() != Convert.ToHexString(plan.Identity))
                throw new InvalidDataException("Interruption proof plan differs.");
            Guid id = proof.GetProperty("AttemptId").GetGuid();
            var attempt = attempts.FirstOrDefault(a => a.GetProperty("AttemptId").GetGuid() == id);
            if (
                attempt.ValueKind == JsonValueKind.Undefined
                || attempt.GetProperty("Status").GetString() != "Incomplete"
                || attempt.GetProperty("Reason").GetString() != "Cancelled"
            )
                continue;
            PersistedCleanupIsClear(attempt);
            byte[] record = Convert.FromBase64String(
                proof.GetProperty("CommittedRecord").GetString()!
            );
            Guid segment = proof.GetProperty("Segment").GetGuid();
            int observation = events.FindIndex(v =>
                v.Segment == segment
                && IsInterruption(v)
                && RunEvents.Encode(v).AsSpan().SequenceEqual(record)
            );
            int stop = events.FindIndex(v =>
                v.Segment == segment
                && v.Kind == RunEventKind.SegmentStopped
                && v.Reason == RunStopReason.Cancelled
            );
            if (observation < 0 || stop <= observation)
                throw new InvalidDataException(
                    "The canceled attempt has no committed observation before its canceled segment stop."
                );
            return new(id, attempt.GetProperty("Sequence").GetInt32(), segment, stop);
        }
        return null;
    }

    private static bool ValidateResumedInterruption(
        EventJournalFactory factory,
        string directory,
        RunPlan plan
    )
    {
        var canceled =
            FindCancelledAttempt(factory, directory, plan)
            ?? throw new InvalidDataException(
                "No recorded canceled attempt proves the required interruption."
            );
        bool resumed = Attempts(directory, plan.RunId)
            .Any(a =>
                a.GetProperty("Stage").GetString() == "resume"
                && a.GetProperty("Status").GetString() == "Succeeded"
                && a.GetProperty("Sequence").GetInt32() > canceled.Sequence
                && a.TryGetProperty("ResumeOfAttempt", out var source)
                && source.ValueKind == JsonValueKind.String
                && source.GetGuid() == canceled.AttemptId
                && PersistedCleanupIsClear(a)
            );
        var events = RawEvents(factory, directory, plan);
        bool progressed = events
            .Skip(canceled.StopIndex + 1)
            .Any(v =>
                v.Segment != canceled.Segment
                && v.Kind is RunEventKind.CellOpened or RunEventKind.GameTerminal
            );
        if (!resumed || !progressed)
            throw new InvalidDataException(
                "A subsequent successful resume and committed logical progress are required."
            );
        return true;
    }

    private static bool PersistedCleanupIsClear(JsonElement attempt)
    {
        if (
            attempt.GetProperty("ReservedBytesAtExit").GetInt64() != 0
            || attempt.GetProperty("Cleanup").ValueKind != JsonValueKind.Object
            || !attempt.GetProperty("Cleanup").GetProperty("IsClear").GetBoolean()
        )
            throw new InvalidDataException("Persisted attempt cleanup is not clear.");
        return true;
    }

    private static void Compare(
        Dictionary<GameKey, List<RunEvent>> baseline,
        Dictionary<GameKey, List<RunEvent>> actual
    )
    {
        foreach (var (key, expected) in baseline)
        {
            if (!actual.TryGetValue(key, out var game) || game.Count != expected.Count)
                throw new InvalidDataException("Per-game event count differs: " + key);
            for (int i = 0; i < game.Count; i++)
                if (!Logical(game[i]).AsSpan().SequenceEqual(Logical(expected[i])))
                    throw new InvalidDataException($"Logical event differs: {key}, index {i}.");
        }
    }

    private static long RecordedCudaExecutions(string directory)
    {
        long total = 0;
        foreach (string path in Directory.EnumerateFiles(directory, "attempt-*.json"))
        {
            using var attempt = JsonDocument.Parse(File.ReadAllBytes(path));
            if (
                attempt.RootElement.TryGetProperty("Cleanup", out var cleanup)
                && cleanup.ValueKind == JsonValueKind.Object
                && cleanup.TryGetProperty("Cuda", out var cuda)
                && cuda.ValueKind == JsonValueKind.Object
            )
                total = checked(total + cuda.GetProperty("Executions").GetInt64());
        }
        return total;
    }

    private static void SaveAttempt(
        string directory,
        Guid runId,
        string stage,
        RunOutcome outcome,
        Guid? attemptId = null,
        Guid? resumeOfAttempt = null
    )
    {
        int next =
            Attempts(directory, runId)
                .Select(a => a.GetProperty("Sequence").GetInt32())
                .DefaultIfEmpty(0)
                .Max() + 1;
        Guid id = attemptId ?? Guid.NewGuid();
        WriteCommittedNew(
            Path.Combine(directory, "attempt-" + id.ToString("N") + ".json"),
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    RunId = runId,
                    AttemptId = id,
                    Sequence = next,
                    ResumeOfAttempt = resumeOfAttempt,
                    Stage = stage,
                    Build,
                    Status = outcome.Status.ToString(),
                    Reason = outcome.Reason.ToString(),
                    outcome.Error,
                    outcome.ReportPath,
                    outcome.WallTime,
                    outcome.PeakReservedBytes,
                    outcome.ReservedBytesAtExit,
                    outcome.Cleanup,
                },
                Json
            )
        );
    }

    private static void Summary(string output, RunPlan plan, string status, List<object> arms) =>
        WriteAtomic(
            Path.Combine(output, "acceptance-summary.json"),
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    Format = "schaleim-acceptance/v1",
                    Status = status,
                    Seed = plan.Boards.RootSeed,
                    plan.RunId,
                    plan.PlannedGames,
                    ProtocolSha256 = HashFile(Path.Combine(output, "protocol.json")),
                    Build,
                    Artifacts = Arms.Select(arm => arm.Name)
                        .Where(arm => Directory.Exists(Path.Combine(output, arm)))
                        .ToDictionary(
                            arm => arm,
                            arm =>
                                Directory
                                    .EnumerateFiles(Path.Combine(output, arm))
                                    .Where(path =>
                                        path.EndsWith(".json", StringComparison.Ordinal)
                                        || Path.GetFileName(path) is "boards.bin" or "events.bin"
                                    )
                                    .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                                    .Select(path => new
                                    {
                                        File = Path.GetFileName(path),
                                        Bytes = new FileInfo(path).Length,
                                        Sha256 = HashFile(path),
                                    })
                                    .ToArray()
                        ),
                    SemanticId = Encoding.UTF8.GetString(plan.SemanticId),
                    Arms = arms,
                },
                Json
            )
        );

    private void Progress(string kind, string arm, object? detail) =>
        logger.ZLogInformation(
            $"Acceptance event={kind:@Event} arm={arm:@Arm} detail={detail:@Detail:json}."
        );

    private static void WriteNew(string path, byte[] bytes)
    {
        using var file = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read
        );
        file.Write(bytes);
        file.Flush(true);
        file.Position = 0;
        var actual = new byte[bytes.Length];
        file.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(bytes))
            throw new IOException("Acceptance artifact readback failed.");
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        WriteNew(temporary, bytes);
        File.Move(temporary, path, true);
    }

    private static void WriteCommittedNew(string path, byte[] bytes)
    {
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        WriteNew(temporary, bytes);
        File.Move(temporary, path);
    }

    private static byte[] QualityPresets(JsonElement report)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (JsonElement preset in report.GetProperty("presets").EnumerateArray())
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in preset.EnumerateObject())
                {
                    if (property.Name != "strategies")
                    {
                        property.WriteTo(writer);
                        continue;
                    }
                    writer.WriteStartArray("strategies");
                    foreach (JsonElement strategy in property.Value.EnumerateArray())
                    {
                        writer.WriteStartObject();
                        foreach (JsonProperty field in strategy.EnumerateObject())
                            if (field.Name != "attempts")
                                field.WriteTo(writer);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return stream.ToArray();
    }

    private static string HashFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
