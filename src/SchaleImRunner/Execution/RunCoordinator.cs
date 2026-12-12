using Microsoft.Extensions.Logging;
using SchaleImRunner.Cuda;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;
using ZLogger;

namespace SchaleImRunner.Execution;

public sealed record RunOutcome(RunStatus Status, RunStopReason Reason, string? ReportPath = null)
{
    public string? Error { get; init; }
    public TimeSpan WallTime { get; init; }
    public long PeakReservedBytes { get; init; }
    public long ReservedBytesAtExit { get; init; }
    public RunCleanupSnapshot? Cleanup { get; init; }
}

public sealed class RunCoordinator(
    SamplerFactory samplers,
    BoardStoreFactory boards,
    EventJournalFactory journals,
    PolicyEvaluatorFactory policies,
    ILogger<RunCoordinator> logger,
    TimeProvider clock
)
{
    public Task<RunOutcome> ExecuteAsync(
        string directory,
        RunPlan plan,
        RunOptions? options = null,
        bool resume = false,
        CancellationToken cancellationToken = default
    ) => Execute(directory, plan, options ?? new(), resume, false, cancellationToken);

    public Task<RunOutcome> VerifyAsync(
        string directory,
        RunOptions? options = null,
        CancellationToken cancellationToken = default
    ) =>
        Execute(
            directory,
            RunPlan.Read(Path.Combine(directory, "plan.json")),
            (options ?? new()) with
            {
                VerifySelections = true,
            },
            true,
            true,
            cancellationToken
        );

    private async Task<RunOutcome> Execute(
        string directory,
        RunPlan plan,
        RunOptions options,
        bool resume,
        bool verifyOnly,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        options.Validate();
        long started = clock.GetTimestamp();
        using var resources = new RunResources(options.ContinuationRoots, clock);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var deadline = options.TimeLimit is { } duration
            ? new CancellationTokenSource(duration, clock)
            : new CancellationTokenSource();
        using var deadlineRegistration = deadline.Token.Register(stopping.Cancel);
        RunStopReason CancellationReason() =>
            deadline.IsCancellationRequested ? RunStopReason.Deadline : RunStopReason.Cancelled;
        RunOutcome result;
        var diagnostics = new RunDiagnostics();
        try
        {
            result = await ExecuteOwned(
                    directory,
                    plan,
                    options,
                    resources,
                    resume,
                    verifyOnly,
                    stopping,
                    CancellationReason,
                    diagnostics
                )
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            RunStopReason reason =
                error is OperationCanceledException ? CancellationReason() : Classify(error);
            result = new(RunEvents.StatusFor(reason), reason) { Error = error.Message };
        }
        var snapshot = resources.Snapshot;
        RunCleanupSnapshot? cleanup = diagnostics.Broker?.CleanupSnapshot;
        if (
            result.Status == RunStatus.Succeeded
            && (cleanup is not { IsClear: true } || snapshot.ReservedBytes != 0)
        )
            result = new(RunStatus.Failed, RunStopReason.InvariantViolation)
            {
                Error = "Run owners did not release every logical resource.",
            };
        result = result with
        {
            WallTime = clock.GetElapsedTime(started),
            PeakReservedBytes = snapshot.PeakReservedBytes,
            ReservedBytesAtExit = snapshot.ReservedBytes,
            Cleanup = cleanup,
        };
        logger.ZLogInformation(
            $"event={"RunStopped":@Event} Run segment stopped: status={result.Status:@status}, reason={result.Reason:@reason}, elapsedMilliseconds={result.WallTime.TotalMilliseconds}, cudaExecutions={cleanup?.Cuda?.Executions ?? 0:@cudaExecutions}, cudaCpuSelections={cleanup?.Cuda?.CpuSelections ?? 0:@cudaCpuSelections}, cudaUnsupportedRequests={cleanup?.Cuda?.UnsupportedRequests ?? 0:@cudaUnsupportedRequests}, cudaUnavailableRequests={cleanup?.Cuda?.UnavailableRequests ?? 0:@cudaUnavailableRequests}, cudaCapacityRejections={cleanup?.Cuda?.CapacityRejections ?? 0:@cudaCapacityRejections}, peakReservedBytes={result.PeakReservedBytes}, reservedBytesAtExit={result.ReservedBytesAtExit}, error={result.Error}"
        );
        return result;
    }

    private async Task<RunOutcome> ExecuteOwned(
        string directory,
        RunPlan plan,
        RunOptions options,
        RunResources resources,
        bool resume,
        bool verifyOnly,
        CancellationTokenSource stopping,
        Func<RunStopReason> cancellationReason,
        RunDiagnostics diagnostics
    )
    {
        long preparationStart = clock.GetTimestamp();
        var runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        logger.ZLogInformation(
            $"event={"RunStarted":@Event} Preparing run: plannedGames={plan.PlannedGames}, resume={resume:@resume}, verifyOnly={verifyOnly:@verifyOnly}, runtime={runtime:@runtime}."
        );
        Directory.CreateDirectory(directory);
        using var runLock = new FileStream(
            Path.Combine(directory, "run.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
        string planPath = Path.Combine(directory, "plan.json");
        if (resume)
        {
            if (!RunPlan.Read(planPath).Identity.SequenceEqual(plan.Identity))
                throw new InvalidDataException("Resume plan differs from the saved run.");
        }
        else
            plan.Save(planPath);

        OpeningBookCatalog? openingBooks = options.OpeningBookDirectory is { } directoryOfBooks
            ? OpeningBookCatalog.LoadDirectory(directoryOfBooks)
            : null;
        using var bookReservation = openingBooks is { EstimatedBytes: > 0 }
            ? resources.Reserve(openingBooks.EstimatedBytes)
            : null;
        if (openingBooks is not null)
            foreach (var preset in plan.Presets)
            foreach (var book in openingBooks.ForPreset(preset))
                logger.ZLogDebug(
                    $"Opening book loaded: preset={System.Text.Encoding.UTF8.GetString(preset.Id)}, strategy={book.Strategy}, depth={book.Depth}, entries={book.EntryCount}, sha256={System.Text.Encoding.UTF8.GetString(book.Hash)}"
                );
        await using var cpu = policies.Create(
            new ObservationBrokerOptions
            {
                Device = options.Device,
                Workers = options.Workers,
                CacheBytes = options.CacheBytes,
            },
            resources,
            openingBooks
        );
        diagnostics.Broker = cpu.Broker;
        var evaluators = new PolicyEvaluator[plan.Presets.Length];
        for (int p = 0; p < evaluators.Length; p++)
            evaluators[p] = cpu.ForPreset(plan.Presets[p]);
        var compiledValues = new CompiledSampler[plan.Presets.Length];
        long retained = 0;
        for (int p = 0; p < compiledValues.Length; p++)
        {
            Preset preset = plan.Presets[p];
            compiledValues[p] = await cpu
                .Broker.Scheduler.RunAsync(
                    (_, ct) => samplers.Create(preset, cancellationToken: ct),
                    stopping.Token
                )
                .ConfigureAwait(false);
            retained = checked(retained + compiledValues[p].RetainedBytes);
        }
        var compiled = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(
            compiledValues
        );
        using var retainedSamplerReservation = resources.Reserve(retained);
        string boardPath = Path.Combine(directory, "boards.bin");
        if (verifyOnly && !File.Exists(boardPath))
            return new(RunStatus.Incomplete, RunStopReason.Interrupted);
        using var boardStore =
            File.Exists(boardPath) && resume
                ? boards.Resume(boardPath, plan.Boards, compiled)
                : boards.Create(boardPath, plan.Boards, compiled);
        int totalBoards = checked(plan.Presets.Length * plan.BoardsPerPreset);
        if (verifyOnly && boardStore.Count != totalBoards)
            return new(RunStatus.Incomplete, RunStopReason.Interrupted);
        while (boardStore.Count < totalBoards)
        {
            int end = Math.Min(totalBoards, boardStore.Count + 128);
            for (int index = boardStore.Count; index < end; index++)
            {
                stopping.Token.ThrowIfCancellationRequested();
                int p = index / plan.BoardsPerPreset;
                int ordinal = index % plan.BoardsPerPreset;
                UInt128 rank = plan.Boards.DrawRank(p, ordinal, compiled[p].Total);
                boardStore.Append(p, ordinal, rank, compiled[p].Unrank(rank));
            }
            boardStore.Commit();
        }
        var boardReceipt = boardStore.Commit();
        string journalPath = Path.Combine(directory, "events.bin");
        if (verifyOnly && !File.Exists(journalPath))
            return new(RunStatus.Incomplete, RunStopReason.Interrupted);
        using var journal =
            File.Exists(journalPath) && resume
                ? journals.Resume(journalPath, plan.Identity)
                : journals.Create(journalPath, plan.Identity);
        long phaseStart = clock.GetTimestamp();
        logger.ZLogInformation(
            $"event={"ReplayStarted":@Event} Checking saved history: events={journal.Count}, verifySelections={options.VerifySelections:@verifySelections}."
        );
        var previousResults = RunResultStore.LoadLatest(directory, plan);
        if (
            previousResults is not null
            && !previousResults.BoardCommitHash.AsSpan().SequenceEqual(boardReceipt.Hash)
        )
            throw new InvalidDataException(
                "Saved results refer to a different committed board store."
            );
        var replay = await RunReplay
            .ReplayAsync(
                plan,
                boardStore,
                journal,
                cpu,
                options.VerifySelections,
                previousResults,
                stopping.Token
            )
            .ConfigureAwait(false);
        double initialReplaySeconds = clock.GetElapsedTime(phaseStart).TotalSeconds;
        logger.ZLogInformation(
            $"event={"ReplayCompleted":@Event} Initial replay completed: events={replay.CommittedEventCount:@replayedEvents}, elapsedMilliseconds={clock.GetElapsedTime(phaseStart).TotalMilliseconds}, bookHits={cpu.BookHits:@bookHits}, bookMisses={cpu.BookMisses:@bookMisses}"
        );
        bool allTerminal = AllTerminal(plan, replay);
        string reportPath = Path.Combine(directory, "report.json");
        var reportData =
            previousResults?.CommittedEventCount == journal.Count
                ? previousResults.Data
                : MergeMeasurements(replay, previousResults?.Data);
        if (File.Exists(reportPath) || allTerminal)
        {
            if (!allTerminal)
                throw new InvalidDataException("A final report exists for unfinished games.");
            await cpu.DisposeAsync().ConfigureAwait(false);
            if (!cpu.Broker.CleanupSnapshot.IsOwnerClear)
                ThrowHelper.ThrowIfInvalidOperation("Policy owners did not stop.");
            if (replay.EndsWithStop && replay.LastStopReason != RunStopReason.None)
            {
                if (verifyOnly)
                    return new(RunEvents.StatusFor(replay.LastStopReason), replay.LastStopReason);
                journal.Append(
                    RunEvents.Encode(RunEvents.Stopped(Guid.NewGuid(), RunStopReason.None))
                );
                journal.Commit();
            }
            var finalResults = new SavedRunResults(
                journal.Count,
                boardReceipt.Hash.ToArray(),
                journal.LastHash.ToArray(),
                RunStatus.Succeeded,
                RunStopReason.None,
                reportData
            )
            {
                HistoricalReportHash = previousResults?.HistoricalReportHash,
            };
            byte[] expected = RunReport.Generate(
                plan,
                reportData,
                boardReceipt.Hash,
                journal.LastHash,
                RunStatus.Succeeded
            );
            if (previousResults?.CommittedEventCount != journal.Count && File.Exists(reportPath))
                finalResults = finalResults with
                {
                    HistoricalReportHash = RunResultStore.CheckHistoricalReport(
                        reportPath,
                        expected
                    ),
                };
            reportPath = RunResultStore.PublishReport(directory, finalResults, expected);
            RunResultStore.Save(directory, plan, finalResults);
            if (verifyOnly && options.ExportTablesDirectory is { } tableDirectory)
            {
                var boardDigest = VerifiedTables.Write(
                    tableDirectory,
                    boardStore,
                    reportData.Games
                );
                logger.ZLogInformation(
                    $"event={"TablesVerified":@Event} Exported board digest={boardDigest:@boardDigest}."
                );
            }
            return new(RunStatus.Succeeded, RunStopReason.None, reportPath);
        }
        if (verifyOnly)
            return new(RunStatus.Incomplete, RunStopReason.Interrupted);

        Guid segment = Guid.NewGuid();
        logger.ZLogInformation($"Playing planned games: plannedGames={plan.PlannedGames}.");
        // Replay is private to this execution; continue in its index instead of retaining a copy.
        var liveGames = replay.MutableGames;
        var reader = new PlannedBoardReader(boardStore, plan.BoardsPerPreset);
        var attempts = reportData.Attempts.ToList();
        var admitted = new List<Cursor>(options.ActiveGames);
        long playStart = clock.GetTimestamp();
        double preparationSeconds = clock.GetElapsedTime(preparationStart, phaseStart).TotalSeconds;
        RunStopReason stopReason = RunStopReason.None;
        string? errorText = null;
        var running = new List<PendingStep>(options.ActiveGames);
        var tasks = new Task<PolicyProposal>[options.ActiveGames];
        Cursor? failed = null;
        int checkpoint = 0;
        void RecordAttempt(Cursor cursor) =>
            attempts.Add(
                new(
                    cursor.Key,
                    segment,
                    cursor.Game.Terminal,
                    cursor.Game.Terminal ? RunStopReason.None
                        : ReferenceEquals(cursor, failed)
                        || RunEvents.StatusFor(stopReason) == RunStatus.Incomplete
                            ? stopReason
                        : RunStopReason.Cancelled,
                    cursor.PreparationSeconds,
                    cursor.PlaySeconds ?? clock.GetElapsedTime(cursor.Started).TotalSeconds
                )
            );
        void Append(RunEvent value)
        {
            if (
                value.Kind
                is RunEventKind.GameStarted
                    or RunEventKind.CellOpened
                    or RunEventKind.GameTerminal
            )
            {
                var game = liveGames[value.Key];
                RunEvents.AppendValidated(journal, value, game.Trace);
                if (value.Kind == RunEventKind.GameTerminal)
                {
                    game.Terminal = true;
                    game.Controller.ReleaseCompletedBoard();
                }
            }
            else
                RunEvents.AppendValidated(journal, value);
            if (++checkpoint >= options.CheckpointEvents)
            {
                journal.Commit();
                checkpoint = 0;
                options.EventCommitted?.Invoke(value);
            }
        }
        try
        {
            int next = 0;
            while (next < plan.PlannedGames || running.Count != 0)
            {
                stopping.Token.ThrowIfCancellationRequested();
                while (next < plan.PlannedGames && running.Count < options.ActiveGames)
                {
                    GameKey key = KeyAt(plan, next++, options.ReverseOrder);
                    long gamePreparation = clock.GetTimestamp();
                    Cursor cursor;
                    RunEvent admission;
                    if (replay.Games.TryGetValue(key, out var prior))
                    {
                        if (prior.Terminal)
                            continue;
                        cursor = new(prior, evaluators[key.PresetIndex]);
                        admission = RunEvents.Resumed(
                            key,
                            segment,
                            cursor.Controller.State,
                            cursor.Memory
                        );
                    }
                    else
                    {
                        var board = reader.Read(key);
                        var game = new ReplayedGame(
                            key,
                            new GameController(plan.Presets[key.PresetIndex], board.Placements),
                            PolicyMemory.Create(key.Strategy)
                        );
                        liveGames.Add(key, game);
                        cursor = new(game, evaluators[key.PresetIndex]);
                        admission = RunEvents.Started(
                            key,
                            segment,
                            cursor.Controller.State,
                            cursor.Memory
                        );
                    }
                    cursor.Started = gamePreparation;
                    admitted.Add(cursor);
                    Append(admission);
                    cursor.PreparationSeconds = clock.GetElapsedTime(gamePreparation).TotalSeconds;
                    cursor.Started = clock.GetTimestamp();
                    if (cursor.Controller.State.IsComplete)
                    {
                        Append(
                            RunEvents.Terminal(key, segment, cursor.Controller.State, cursor.Memory)
                        );
                        cursor.PlaySeconds = clock.GetElapsedTime(cursor.Started).TotalSeconds;
                        RecordAttempt(cursor);
                        admitted.Remove(cursor);
                        cursor.Game.CompactTerminal();
                        continue;
                    }
                    running.Add(new(cursor, Select(cursor, stopping.Token)));
                }
                if (running.Count == 0)
                    continue;
                for (int i = 0; i < running.Count; i++)
                    tasks[i] = running[i].Selection;
                Task<PolicyProposal> completed = await Task.WhenAny(tasks.AsSpan(0, running.Count))
                    .ConfigureAwait(false);
                Array.Clear(tasks);
                int index = 0;
                while (!ReferenceEquals(running[index].Selection, completed))
                    index++;
                Cursor current = running[index].Cursor;
                failed = current;
                PolicyProposal proposal = await completed.ConfigureAwait(false);
                stopping.Token.ThrowIfCancellationRequested();
                running.RemoveAt(index);
                RunReplay.CaptureB2(current.Game);
                Observation observation = current.Controller.Open(proposal.Cell);
                current.Memory = Policy.Apply(current.Memory, proposal, observation);
                if (
                    observation.IsDiscovery
                    && observation.Before.RemainingCount == 1
                    && current.Game.B2Reached
                )
                    current.Game.M2 = current.Game.Misses - current.Game.B2StartMisses;
                Append(
                    RunEvents.Opened(current.Key, segment, proposal, observation, current.Memory)
                );
                if (current.Controller.State.IsComplete)
                {
                    Append(
                        RunEvents.Terminal(
                            current.Key,
                            segment,
                            current.Controller.State,
                            current.Memory
                        )
                    );
                    current.PlaySeconds = clock.GetElapsedTime(current.Started).TotalSeconds;
                    RecordAttempt(current);
                    admitted.Remove(current);
                    current.Game.CompactTerminal();
                }
                else
                    running.Add(new(current, Select(current, stopping.Token)));
                failed = null;
            }
        }
        catch (Exception error)
        {
            stopReason =
                error is OperationCanceledException ? cancellationReason() : Classify(error);
            errorText = error.Message;
            stopping.Cancel();
        }
        finally
        {
            if (stopReason != RunStopReason.None)
                stopping.Cancel();
            foreach (var work in running)
                try
                {
                    await work.Selection.ConfigureAwait(false);
                }
                catch
                { /* Observe every admitted completion before releasing its pool. */
                }
        }
        foreach (var cursor in admitted)
            RecordAttempt(cursor);
        // A faulted writer cannot record its own failure; retain its original classification for recovery.
        if (stopReason is RunStopReason.Storage or RunStopReason.CorruptJournal)
            return new(RunStatus.Failed, stopReason) { Error = errorText };
        if (stopReason != RunStopReason.None && failed is not null)
            Append(
                RunEvents.Failure(
                    failed.Key,
                    segment,
                    failed.Controller.State,
                    failed.Memory,
                    stopReason
                )
            );
        // A durable terminal prefix may precede a lost stop notification; do not change that prefix's hash on resume.
        if (!allTerminal || stopReason != RunStopReason.None)
        {
            Append(RunEvents.Stopped(segment, stopReason));
            journal.Commit();
        }
        double playSeconds = clock.GetElapsedTime(playStart).TotalSeconds;
        // Device teardown is part of success; publish only after all CPU/GPU owners have stopped.
        phaseStart = clock.GetTimestamp();
        await cpu.DisposeAsync().ConfigureAwait(false);
        double cleanupSeconds = clock.GetElapsedTime(phaseStart).TotalSeconds;
        logger.ZLogInformation(
            $"event={"OwnersStopped":@Event} Policy owners stopped: elapsedMilliseconds={clock.GetElapsedTime(phaseStart).TotalMilliseconds}, bookHits={cpu.BookHits:@bookHits}, bookMisses={cpu.BookMisses:@bookMisses}"
        );
        if (!cpu.Broker.CleanupSnapshot.IsOwnerClear)
            ThrowHelper.ThrowIfInvalidOperation(
                "CPU/GPU owners retained active work or logical capacities after shutdown."
            );
        RunStatus status = RunEvents.StatusFor(stopReason);
        var finalSnapshot = new ReplaySnapshot(
            liveGames,
            journal.Count,
            replay.FailureCount + (stopReason != RunStopReason.None && failed is not null ? 1 : 0),
            replay.StoppedSegmentCount + 1,
            stopReason,
            plan.IdentityMemory
        );
        var finalData = RunReportData.FromReplay(finalSnapshot) with
        {
            Attempts = attempts.ToArray(),
            Segments =
            [
                .. reportData.Segments,
                new(
                    segment,
                    resume,
                    preparationSeconds,
                    initialReplaySeconds,
                    playSeconds,
                    cleanupSeconds,
                    stopReason
                ),
            ],
        };
        phaseStart = clock.GetTimestamp();
        RunResultStore.Save(
            directory,
            plan,
            new(
                journal.Count,
                boardReceipt.Hash.ToArray(),
                journal.LastHash.ToArray(),
                status,
                stopReason,
                finalData
            )
        );
        byte[] report = RunReport.Generate(
            plan,
            finalData,
            boardReceipt.Hash,
            journal.LastHash,
            status,
            stopReason
        );
        string destination =
            status == RunStatus.Succeeded
                ? reportPath
                : Path.Combine(directory, "report.provisional-" + segment.ToString("N") + ".json");
        ReportPublisher.Publish(destination, report);
        ReportPublisher.Publish(
            Path.ChangeExtension(destination, ".md"),
            RunReportMarkdown.Generate(report, Path.GetFileName(destination))
        );
        logger.ZLogInformation(
            $"Results and report published: elapsedMilliseconds={clock.GetElapsedTime(phaseStart).TotalMilliseconds}"
        );
        return new(status, stopReason, destination) { Error = errorText };
    }

    private static RunReportData MergeMeasurements(ReplaySnapshot replay, RunReportData? previous)
    {
        var data = RunReportData.FromReplay(replay);
        if (previous is null)
            return data;
        var attempts = previous.Attempts.ToDictionary(a => (a.Key, a.Segment));
        foreach (var attempt in data.Attempts)
            attempts.TryAdd((attempt.Key, attempt.Segment), attempt);
        return data with { Attempts = attempts.Values.ToArray(), Segments = previous.Segments };
    }

    private static async Task<PolicyProposal> Select(Cursor cursor, CancellationToken token)
    {
        PolicyPlan plan = Policy.Prepare(cursor.Controller.State, cursor.Memory);
        return Policy.Finish(
            plan,
            await cursor.Evaluator.EvaluateAsync(plan, token).ConfigureAwait(false)
        );
    }

    private static bool AllTerminal(RunPlan plan, ReplaySnapshot replay)
    {
        if (replay.Games.Count != plan.PlannedGames)
            return false;
        foreach (var game in replay.Games.Values)
            if (!game.Terminal)
                return false;
        return true;
    }

    private static GameKey KeyAt(RunPlan plan, int index, bool reverse)
    {
        if (reverse)
            index = plan.PlannedGames - 1 - index;
        int board = index / plan.Strategies.Length;
        return new(
            board / plan.BoardsPerPreset,
            board % plan.BoardsPerPreset,
            plan.Strategies[index % plan.Strategies.Length]
        );
    }

    private static RunStopReason Classify(Exception error) =>
        error switch
        {
            CudaExecutionException => RunStopReason.DeviceFailure,
            ObservationResourceLimitException
            or ContinuationResourceLimitException
            or SamplerLimitException
            or OutOfMemoryException => RunStopReason.ResourceLimit,
            OperationCanceledException => RunStopReason.Cancelled,
            OverflowException => RunStopReason.NumericInvariant,
            InvalidDataException => RunStopReason.CorruptJournal,
            IOException or UnauthorizedAccessException => RunStopReason.Storage,
            _ => RunStopReason.InvariantViolation,
        };

    private sealed class Cursor(ReplayedGame game, PolicyEvaluator evaluator)
    {
        public readonly ReplayedGame Game = game;
        public GameKey Key => Game.Key;
        public GameController Controller => Game.Controller;
        public PolicyMemory Memory
        {
            get => Game.Memory;
            set => Game.Memory = value;
        }
        public readonly PolicyEvaluator Evaluator = evaluator;
        public long Started;
        public double PreparationSeconds;
        public double? PlaySeconds;
    }

    private readonly record struct PendingStep(Cursor Cursor, Task<PolicyProposal> Selection);

    private sealed class RunDiagnostics
    {
        public ObservationBroker? Broker;
    }
}
