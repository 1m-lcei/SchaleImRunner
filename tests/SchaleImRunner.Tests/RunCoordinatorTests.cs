using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Tests;

public class RunCoordinatorTests
{
    private static readonly Preset Rows = new("rows"u8, new(1, 9, 2), new(1, 3, 0), new(2, 2, 0));

    [Test]
    public async Task VerifyExportsJoinedTerminalRowsOnlyToANewDirectory()
    {
        using var directory = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 2);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1)));
        var tables = Path.Combine(directory.Path, "public-tables");
        var options = Options(1) with { ExportTablesDirectory = tables };
        Success(await coordinator.VerifyAsync(directory.Path, options));
        var boards = ReadTable("boards.csv.gz");
        var games = ReadTable("games.csv.gz");
        Check(boards.Length == 3 && games.Length == 3, "Exported table row count differs.");
        for (int i = 0; i < 2; i++)
        {
            var board = boards[i + 1].Split(',');
            var game = games[i + 1].Split(',');
            Check(
                board[0] == "0"
                    && board[1] == i.ToString(CultureInfo.InvariantCulture)
                    && board[3].Split(' ').Length == 2,
                "Exported board key or layout differs."
            );
            Check(
                game[0] == board[0]
                    && game[1] == board[1]
                    && game[2] == "P01"
                    && int.Parse(game[3], CultureInfo.InvariantCulture)
                        - int.Parse(game[4], CultureInfo.InvariantCulture)
                        == Rows.Area
                    && game[5] == "0"
                    && game[6] == ""
                    && game[7] == ""
                    && game[8].Length == 64,
                "Exported game key or measurements differ."
            );
        }
        Check(
            (await coordinator.VerifyAsync(directory.Path, options)).Status == RunStatus.Failed,
            "Existing export was overwritten."
        );

        string[] ReadTable(string name)
        {
            using var file = File.OpenRead(Path.Combine(tables, name));
            using var gzip = new System.IO.Compression.GZipStream(
                file,
                System.IO.Compression.CompressionMode.Decompress
            );
            using var reader = new StreamReader(gzip);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
    }

    [Test]
    public async Task SavedRuntimeEndgamesAndTimesRegenerateWithoutBoardOrEventStores()
    {
        using var directory = new RunDirectory();
        var domino = new Preset("domino"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        var plan = new RunPlan(7, [domino], [StrategyId.P01, StrategyId.L08], 2);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(2)));
        var saved = RunResultStore.LoadLatest(directory.Path, plan)!;
        Check(
            saved.Data.Games.All(g =>
                g.Terminal && g.B2Reached && g.M2 == g.Misses && g.W2Star == 23
            ),
            "Runtime did not capture initial domino endgames."
        );
        Check(
            saved.Data.Attempts.Length == 4
                && saved.Data.Attempts.All(a =>
                    a.Completed && a.PlaySeconds >= 0 && a.PreparationSeconds >= 0
                ),
            "Runtime attempt timing was not saved."
        );
        Success(await coordinator.VerifyAsync(directory.Path, Options(1)));
        string reportPath = System.IO.Path.Combine(directory.Path, "report.json");
        byte[] report = File.ReadAllBytes(reportPath);
        File.Delete(reportPath);
        File.Delete(System.IO.Path.Combine(directory.Path, "report.md"));
        File.Delete(System.IO.Path.Combine(directory.Path, "events.bin"));
        File.Delete(System.IO.Path.Combine(directory.Path, "boards.bin"));
        RunResultStore.Regenerate(directory.Path);
        Check(
            report.AsSpan().SequenceEqual(File.ReadAllBytes(reportPath)),
            "Saved-only regeneration changed the report."
        );
        Check(
            File.Exists(System.IO.Path.Combine(directory.Path, "report.md")),
            "Markdown summary was not regenerated."
        );
    }

    [Test]
    public async Task MissingResultSnapshotRecoversMeasurementsButMarksTimeUnknown()
    {
        using var directory = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 1);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1)));
        string digest = Digest(directory.Path);
        foreach (string path in Directory.GetFiles(directory.Path, "result-*.json"))
            File.Delete(path);
        File.Delete(System.IO.Path.Combine(directory.Path, "report.json"));
        File.Delete(System.IO.Path.Combine(directory.Path, "report.md"));
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1), resume: true));
        Check(Digest(directory.Path) == digest, "Replay fallback changed outcome measurements.");
        var data = RunResultStore.LoadLatest(directory.Path, plan)!.Data;
        Check(
            data.Attempts.Length == 1
                && data.Attempts[0].Completed
                && data.Attempts[0].PlaySeconds is null,
            "Missing execution time was invented during replay."
        );
    }

    [Test]
    public async Task RecoveryPreservesTheMeasuredReportAndRegeneratesOnlyKnownTimes()
    {
        using var directory = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 1);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1)));
        string report = Path.Combine(directory.Path, "report.json");
        string markdown = Path.ChangeExtension(report, ".md");
        byte[] original = File.ReadAllBytes(report),
            originalMarkdown = File.ReadAllBytes(markdown);
        File.Delete(Directory.GetFiles(directory.Path, "result-*.json").Single());

        var invalid = JsonNode.Parse(original)!.AsObject();
        invalid["attempts"]!["retries"] = 1;
        File.WriteAllText(report, invalid.ToJsonString());
        Check(
            (await coordinator.VerifyAsync(directory.Path, Options(1))).Reason
                == RunStopReason.CorruptJournal,
            "Recovery accepted an invented retry."
        );
        invalid = JsonNode.Parse(original)!.AsObject();
        invalid["presets"]![0]!["strategies"]![0]!["callsSum"] = -1;
        File.WriteAllText(report, invalid.ToJsonString());
        Check(
            (await coordinator.VerifyAsync(directory.Path, Options(1))).Reason
                == RunStopReason.CorruptJournal
                && Directory.GetFiles(directory.Path, "result-*.json").Length == 0
                && Directory.GetFiles(directory.Path, "report.recovered-*").Length == 0,
            "Recovery published data for a conflicting report."
        );

        File.WriteAllBytes(report, original);
        var outcome = await coordinator.VerifyAsync(directory.Path, Options(1));
        Success(outcome);
        var saved = RunResultStore.LoadLatest(directory.Path, plan)!;
        string recovered = Path.Combine(
            directory.Path,
            "report.recovered-" + Convert.ToHexString(saved.JournalCommitHash) + ".json"
        );
        Check(
            outcome.ReportPath == recovered
                && File.ReadAllBytes(report).SequenceEqual(original)
                && File.ReadAllBytes(markdown).SequenceEqual(originalMarkdown),
            "Recovery replaced original timing evidence."
        );
        Check(
            saved.Data.Attempts.Single().PlaySeconds is null && saved.Data.Segments.Length == 0,
            "Recovery invented execution times."
        );
        byte[] replayed = File.ReadAllBytes(recovered);
        var recoveredMarkdown = Path.ChangeExtension(recovered, ".md");
        string text = File.ReadAllText(recoveredMarkdown);
        Check(
            text.Contains("Timing unavailable", StringComparison.Ordinal)
                && !text.Contains("preparation: 0 s", StringComparison.Ordinal),
            "Missing segment times appeared as measured zeros."
        );
        var legacy = RunReportMarkdown.Generate(
            replayed,
            Path.GetFileName(recovered),
            legacyTiming: true
        );
        File.WriteAllBytes(recoveredMarkdown, legacy);
        Check(
            RunResultStore.Regenerate(directory.Path) == recovered
                && File.ReadAllBytes(recoveredMarkdown).SequenceEqual(legacy),
            "Legacy recovered report was overwritten."
        );
        using var document = JsonDocument.Parse(replayed);
        Check(
            document.RootElement.GetProperty("attempts").GetProperty("unknownElapsed").GetInt32()
                == 1,
            "Recovered report did not mark the lost time as missing."
        );
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1), resume: true));
        File.Delete(recovered);
        File.Delete(Path.ChangeExtension(recovered, ".md"));
        Check(
            RunResultStore.Regenerate(directory.Path) == recovered
                && File.ReadAllBytes(recovered).SequenceEqual(replayed),
            "Saved-only regeneration changed the recovered report."
        );
    }

    [Test]
    public async Task ReplayKeepsTheResumedAttemptThatStoppedBeforeItsFirstMove()
    {
        using var directory = new RunDirectory();
        var coordinator = Coordinator();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 1);
        foreach (var stopAt in new[] { RunEventKind.CellOpened, RunEventKind.GameResumed })
        {
            using var cancel = new CancellationTokenSource();
            var stopped = await coordinator.ExecuteAsync(
                directory.Path,
                plan,
                Options(1) with
                {
                    CheckpointEvents = 1,
                    EventCommitted = value =>
                    {
                        if (value.Kind == stopAt)
                        {
                            cancel.Cancel();
                            cancel.Token.ThrowIfCancellationRequested();
                        }
                    },
                },
                resume: stopAt == RunEventKind.GameResumed,
                cancellationToken: cancel.Token
            );
            Check(
                stopped.Reason == RunStopReason.Cancelled,
                "Attempt was not stopped at its checkpoint."
            );
        }
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1), resume: true));
        var measured = RunResultStore.LoadLatest(directory.Path, plan)!.Data;
        Check(
            measured.Attempts.Length == 3 && measured.Attempts.Count(a => a.Completed) == 1,
            "Lost a live attempt."
        );
        foreach (string path in Directory.GetFiles(directory.Path, "result-*.json"))
            File.Delete(path);
        Success(await coordinator.VerifyAsync(directory.Path, Options(1)));
        var recovered = RunResultStore.LoadLatest(directory.Path, plan)!.Data;
        Check(
            recovered.Attempts.SequenceEqual(
                measured.Attempts.Select(a =>
                    a with
                    {
                        PlaySeconds = null,
                        PreparationSeconds = null,
                    }
                )
            ),
            "Journal recovery changed segment attribution or invented elapsed times."
        );
    }

    [Test]
    public async Task EarlierResultFromAnotherBranchCannotContributeAttempts()
    {
        using var branch = new RunDirectory();
        using var current = new RunDirectory();
        using var cancel = new CancellationTokenSource();
        var coordinator = Coordinator();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 2);
        var options = Options(1) with { CheckpointEvents = 1 };
        var stopped = await coordinator.ExecuteAsync(
            branch.Path,
            plan,
            options with
            {
                EventCommitted = e =>
                {
                    if (e.Kind == RunEventKind.CellOpened)
                        cancel.Cancel();
                },
            },
            cancellationToken: cancel.Token
        );
        Check(
            stopped.Reason == RunStopReason.Cancelled,
            "Sibling did not stop with a provisional snapshot."
        );
        Check(
            File.ReadAllText(Path.ChangeExtension(stopped.ReportPath!, ".md"))
                .Contains(
                    $"in `{Path.GetFileName(stopped.ReportPath)}`.\n",
                    StringComparison.Ordinal
                ),
            "Provisional Markdown links to a different report."
        );
        Success(await coordinator.ExecuteAsync(current.Path, plan, options));
        File.Delete(Directory.GetFiles(current.Path, "result-*.json").Single());
        string sibling = Directory.GetFiles(branch.Path, "result-*.json").Single();
        File.Copy(sibling, Path.Combine(current.Path, Path.GetFileName(sibling)));
        var rejected = await coordinator.VerifyAsync(current.Path, options);
        Check(
            rejected.Reason == RunStopReason.CorruptJournal
                && rejected.Error!.Contains("different journal commit", StringComparison.Ordinal),
            "A different prefix of the same plan was accepted as attempt history."
        );
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VerifyRecomputesBothCellAndCandidatesForBookHits(bool changeCell)
    {
        using var baseline = new RunDirectory();
        using var withBook = new RunDirectory();
        var preset = new Preset("verify-book"u8, new(5, 9, 1), new(1, 1, 0), new(1, 1, 0));
        var plan = new RunPlan(42, [preset], [StrategyId.P01], 1);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(baseline.Path, plan, Options(1)));
        using var journal = new EventJournalFactory(
            NullLogger<EventJournal>.Instance,
            TimeProvider.System
        ).Resume(Path.Combine(baseline.Path, "events.bin"), plan.Identity);
        var move = journal
            .ReadCommitted()
            .Select(r => RunEvents.Decode(r))
            .First(e => e.Kind == RunEventKind.CellOpened);
        int cell = changeCell ? (move.Cell + 1) % Cells.Count : move.Cell;
        ulong candidates = changeCell
            ? Cells.All
            : (move.G == Cells.All ? Cells.Bit(cell) : Cells.All);
        string books = Path.Combine(withBook.Path, "books");
        new OpeningBook(
            preset,
            StrategyId.P01,
            1,
            [new(OpeningBook.Key(new PublicState(preset)), candidates, cell)]
        ).Save(Path.Combine(books, "changed.book.json"));
        var options = Options(1) with { OpeningBookDirectory = books };
        Success(await coordinator.ExecuteAsync(withBook.Path, plan, options));
        var rejected = await coordinator.VerifyAsync(withBook.Path, options);
        Check(
            rejected.Reason == RunStopReason.CorruptJournal
                && rejected.Error!.Contains("policy selection", StringComparison.Ordinal),
            "Verification reused a book decision."
        );
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VerifyRejectsChecksumValidResultsThatDisagreeWithEvents(bool inventAttempt)
    {
        using var directory = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 1);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1)));
        var saved = RunResultStore.LoadLatest(directory.Path, plan)!;
        var game = saved.Data.Games[0];
        var changed = game with { TraceHash = new byte[32] };
        foreach (string path in Directory.GetFiles(directory.Path, "result-*.json"))
            File.Delete(path);
        RunResultStore.Save(
            directory.Path,
            plan,
            saved with
            {
                Data = inventAttempt
                    ? saved.Data with
                    {
                        Attempts =
                        [
                            .. saved.Data.Attempts,
                            saved.Data.Attempts[0] with
                            {
                                Segment = Guid.NewGuid(),
                            },
                        ],
                    }
                    : saved.Data with
                    {
                        Games = [changed],
                    },
            }
        );
        var rejected = await coordinator.VerifyAsync(directory.Path, Options(1));
        Check(
            rejected.Status == RunStatus.Failed && rejected.Reason == RunStopReason.CorruptJournal,
            "Verify trusted a checksum-valid result that disagrees with the replayed trace."
        );
    }

    [Test]
    public async Task WorkerOrderReplayAndReportRecoveryKeepTheSameLogicalRun()
    {
        using var first = new RunDirectory();
        using var second = new RunDirectory();
        var plan = new RunPlan(42, [Rows], StrategyDefinitions.All, 2);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(first.Path, plan, Options(1)));
        Success(
            await coordinator.ExecuteAsync(
                second.Path,
                plan,
                Options(8) with
                {
                    ReverseOrder = true,
                }
            )
        );
        Check(
            Digest(first.Path) == Digest(second.Path),
            "Worker count or admission order changed the logical trace."
        );
        Success(await coordinator.VerifyAsync(first.Path, Options(1)));
        byte[] journal = File.ReadAllBytes(System.IO.Path.Combine(first.Path, "events.bin"));
        byte[] report = File.ReadAllBytes(System.IO.Path.Combine(first.Path, "report.json"));
        Success(await coordinator.ExecuteAsync(first.Path, plan, Options(8), resume: true));
        Check(
            journal
                .AsSpan()
                .SequenceEqual(File.ReadAllBytes(System.IO.Path.Combine(first.Path, "events.bin"))),
            "Resuming a complete report appended events."
        );
        File.Delete(System.IO.Path.Combine(first.Path, "report.json"));
        Success(await coordinator.ExecuteAsync(first.Path, plan, Options(1), resume: true));
        Check(
            report
                .AsSpan()
                .SequenceEqual(
                    File.ReadAllBytes(System.IO.Path.Combine(first.Path, "report.json"))
                ),
            "Lost final report was not regenerated from the same committed journal."
        );
    }

    [Test]
    public async Task ReplayFallbackSeparatesTheFailedGameFromCancelledPeers()
    {
        using var directory = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 2);
        bool injected = false;
        var stopped = await Coordinator()
            .ExecuteAsync(
                directory.Path,
                plan,
                Options(2) with
                {
                    CheckpointEvents = 1,
                    EventCommitted = value =>
                    {
                        if (!injected && value.Kind == RunEventKind.CellOpened)
                        {
                            injected = true;
                            throw new InvalidOperationException(
                                "Injected failure after committed opening."
                            );
                        }
                    },
                }
            );
        Check(injected && stopped.Status == RunStatus.Failed, "Expected injected game failure.");
        var saved = RunResultStore.LoadLatest(directory.Path, plan)!;
        Check(
            saved.Data.Attempts.Count(a => a.Reason == RunStopReason.InvariantViolation) == 1
                && saved.Data.Attempts.Count(a => a.Reason == RunStopReason.Cancelled) == 1,
            "Live failure attribution lost cancelled peers."
        );
        foreach (string path in Directory.GetFiles(directory.Path, "result-*.json"))
            File.Delete(path);
        Success(await Coordinator().ExecuteAsync(directory.Path, plan, Options(2), resume: true));
        var restored = RunResultStore.LoadLatest(directory.Path, plan)!;
        Check(
            restored.Data.Attempts.Count(a => a.Reason == RunStopReason.InvariantViolation) == 1
                && restored.Data.Attempts.Count(a => a.Reason == RunStopReason.Cancelled) == 1
                && restored.Data.Attempts.Count(a => a.PlaySeconds is null) == 2,
            "Replay assigned the causal failure to cancelled peers or invented their times."
        );
        Success(await Coordinator().VerifyAsync(directory.Path, Options(1)));
    }

    [Test]
    [Arguments(StrategyId.L06)]
    [Arguments(StrategyId.L15)]
    public async Task CancellationAtCommittedPolicyMemoryResumesToBaseline(StrategyId strategy)
    {
        using var baseline = new RunDirectory();
        using var interrupted = new RunDirectory();
        var plan = new RunPlan(1, [Rows], [strategy], 3);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(baseline.Path, plan, Options(1)));
        using var cancellation = new CancellationTokenSource();
        bool checkpoint = false;
        var options = Options(1) with
        {
            ActiveGames = 1,
            CheckpointEvents = 1,
            EventCommitted = value =>
            {
                if (value.Kind != RunEventKind.CellOpened || value.IsRecovery)
                    return;
                bool wanted =
                    strategy == StrategyId.L06
                        ? value.Revealed is not null
                        : value.Revealed is null && !value.DraftOrder.IsEmpty;
                if (wanted)
                {
                    checkpoint = true;
                    cancellation.Cancel();
                }
            },
        };
        RunOutcome stopped = await coordinator.ExecuteAsync(
            interrupted.Path,
            plan,
            options,
            cancellationToken: cancellation.Token
        );
        Check(checkpoint, "Fixture never reached the requested committed memory boundary.");
        Check(
            stopped.Status == RunStatus.Incomplete && stopped.Reason == RunStopReason.Cancelled,
            $"Cancellation classification changed: {stopped}."
        );
        Check(stopped.ReservedBytesAtExit == 0, "Cancelled selections retained run reservations.");
        Check(
            stopped.Cleanup is { IsClear: true },
            "Cancelled run did not verify CPU/GPU owner cleanup."
        );
        Success(await coordinator.ExecuteAsync(interrupted.Path, plan, Options(8), resume: true));
        Success(await coordinator.VerifyAsync(interrupted.Path, Options(1)));
        Check(
            Digest(interrupted.Path) == Digest(baseline.Path),
            "Resumed policy memory changed the logical run."
        );
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TerminalCommitFaultResumesWithoutDuplicateOpenings(bool footerWasFlushed)
    {
        var boundary = footerWasFlushed
            ? JournalWriteStage.AfterFooterFlush
            : JournalWriteStage.BeforeFooterWrite;
        using var baseline = new RunDirectory();
        using var interrupted = new RunDirectory();
        var full = new Preset("full"u8, new(5, 9, 1), new(1, 3, 0), new(2, 2, 0));
        var plan = new RunPlan(19, [full], [StrategyId.P01], 1);
        Success(await Coordinator().ExecuteAsync(baseline.Path, plan, Options(1)));
        bool armed = false,
            injected = false;
        var factory = new EventJournalFactory(
            NullLogger<EventJournal>.Instance,
            TimeProvider.System
        )
        {
            Fault = stage =>
            {
                if (armed && !injected && stage == boundary)
                {
                    injected = true;
                    throw new IOException("Injected terminal commit failure.");
                }
            },
        };
        var options = Options(1) with
        {
            CheckpointEvents = 1,
            EventCommitted = value =>
            {
                if (value.Kind == RunEventKind.CellOpened && value.Calls == 45)
                    armed = true;
            },
        };
        RunOutcome failed = await Coordinator(factory)
            .ExecuteAsync(interrupted.Path, plan, options);
        Check(
            injected && failed.Status == RunStatus.Failed && failed.ReservedBytesAtExit == 0,
            "Injected terminal write did not fail and clean up."
        );
        Check(
            failed.Cleanup is { IsClear: true },
            "Storage failure lost the post-shutdown cleanup snapshot."
        );
        Check(
            failed.Reason == RunStopReason.Storage,
            $"Storage failure was misclassified: {failed}."
        );
        Success(await Coordinator().ExecuteAsync(interrupted.Path, plan, Options(1), resume: true));
        Success(await Coordinator().VerifyAsync(interrupted.Path, Options(1)));
        Check(
            Digest(interrupted.Path) == Digest(baseline.Path),
            "Terminal commit recovery changed openings or terminal state."
        );
        using var journal = new EventJournalFactory(
            NullLogger<EventJournal>.Instance,
            TimeProvider.System
        ).Resume(System.IO.Path.Combine(interrupted.Path, "events.bin"), plan.Identity);
        var events = journal.ReadCommitted().Select(bytes => RunEvents.Decode(bytes)).ToArray();
        Check(
            events.Count(value => value.Kind == RunEventKind.CellOpened) == 45
                && events.Count(value => value.Kind == RunEventKind.GameTerminal) == 1,
            "Resume duplicated openings or terminal records."
        );
    }

    [Test]
    public async Task AllocationFailureAndCommittedCorruptionHaveDifferentOutcomes()
    {
        using var limited = new RunDirectory();
        using var corrupt = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 1);
        var coordinator = Coordinator();
        RunOutcome refused = await coordinator.ExecuteAsync(
            limited.Path,
            plan,
            Options(1) with
            {
                CheckpointEvents = 1,
                EventCommitted = value =>
                {
                    if (value.Kind == RunEventKind.CellOpened)
                        throw new OutOfMemoryException("Injected allocation failure.");
                },
            }
        );
        Check(
            refused.Status == RunStatus.Incomplete
                && refused.Reason == RunStopReason.ResourceLimit
                && refused.ReservedBytesAtExit == 0,
            "Actual allocation failure was not classified as an incomplete run."
        );
        Success(await coordinator.ExecuteAsync(corrupt.Path, plan, Options(1)));
        string journalPath = System.IO.Path.Combine(corrupt.Path, "events.bin");
        using (
            var file = new FileStream(
                journalPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            file.Position = 100;
            int value = file.ReadByte();
            file.Position = 100;
            file.WriteByte((byte)(value ^ 1));
            file.Flush(true);
        }
        RunOutcome rejected = await coordinator.VerifyAsync(corrupt.Path, Options(1));
        Check(
            rejected.Status == RunStatus.Failed
                && rejected.Reason == RunStopReason.CorruptJournal
                && rejected.ReservedBytesAtExit == 0,
            "Committed corruption was treated as a resumable prefix."
        );
    }

    [Test]
    public async Task VerifyHonorsFailedStopEvenWithoutResults()
    {
        using var directory = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 1);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1)));
        foreach (string path in Directory.GetFiles(directory.Path, "result-*.json"))
            File.Delete(path);
        File.Delete(Path.Combine(directory.Path, "report.json"));
        File.Delete(Path.Combine(directory.Path, "report.md"));
        using (
            var journal = new EventJournalFactory(
                NullLogger<EventJournal>.Instance,
                TimeProvider.System
            ).Resume(Path.Combine(directory.Path, "events.bin"), plan.Identity)
        )
        {
            journal.Append(
                RunEvents.Encode(RunEvents.Stopped(Guid.NewGuid(), RunStopReason.DeviceFailure))
            );
            journal.Commit();
        }
        var failed = await coordinator.VerifyAsync(directory.Path, Options(1));
        Check(
            failed.Status == RunStatus.Failed && failed.Reason == RunStopReason.DeviceFailure,
            "Verify promoted a failed stop."
        );
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1), resume: true));
        Success(await coordinator.VerifyAsync(directory.Path, Options(1)));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task VerifyRejectsContradictorySavedStop(bool changeSegment)
    {
        using var directory = new RunDirectory();
        var plan = new RunPlan(42, [Rows], [StrategyId.P01], 1);
        var coordinator = Coordinator();
        Success(await coordinator.ExecuteAsync(directory.Path, plan, Options(1)));
        var saved = RunResultStore.LoadLatest(directory.Path, plan)!;
        foreach (string path in Directory.GetFiles(directory.Path, "result-*.json"))
            File.Delete(path);
        if (changeSegment)
            saved.Data.Segments[0] = saved.Data.Segments[0] with
            {
                Reason = RunStopReason.DeviceFailure,
            };
        else
            saved = saved with { Reason = RunStopReason.DeviceFailure, Status = RunStatus.Failed };
        RunResultStore.Save(directory.Path, plan, saved);
        var outcome = await coordinator.VerifyAsync(directory.Path, Options(1));
        Check(outcome.Reason == RunStopReason.CorruptJournal, "Saved stop differs from journal.");
    }

    private static RunOptions Options(int workers) => new() { Workers = workers, ActiveGames = 4 };

    private static RunCoordinator Coordinator(EventJournalFactory? journals = null) =>
        new(
            new SamplerFactory(NullLogger<SamplerFactory>.Instance, TimeProvider.System),
            new BoardStoreFactory(NullLogger<BoardStore>.Instance, TimeProvider.System),
            journals
                ?? new EventJournalFactory(NullLogger<EventJournal>.Instance, TimeProvider.System),
            new PolicyEvaluatorFactory(
                new ObservationBrokerFactory(
                    new ObservationKernel(),
                    NullLogger<ObservationBroker>.Instance,
                    TimeProvider.System
                )
            ),
            NullLogger<RunCoordinator>.Instance,
            TimeProvider.System
        );

    private static string Digest(string directory)
    {
        using var report = JsonDocument.Parse(
            File.ReadAllBytes(System.IO.Path.Combine(directory, "report.json"))
        );
        Check(
            report.RootElement.GetProperty("completedGames").GetInt32()
                == report.RootElement.GetProperty("plannedGames").GetInt32(),
            "Final report omitted planned games."
        );
        return report.RootElement.GetProperty("logicalDigest").GetString()!;
    }

    private static void Success(RunOutcome value) =>
        Check(
            value.Status == RunStatus.Succeeded
                && value.Reason == RunStopReason.None
                && value.ReservedBytesAtExit == 0
                && value.Cleanup is { IsClear: true },
            $"Expected durable success with no reservations: {value}."
        );

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class RunDirectory : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SchaleImRunner-integration-" + Guid.NewGuid().ToString("N")
            );

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
