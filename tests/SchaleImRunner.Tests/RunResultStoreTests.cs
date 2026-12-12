using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Tests;

public class RunResultStoreTests
{
    [Test]
    public async Task SavedResultsRegenerateReportWithoutBoardsOrEvents()
    {
        using var directory = new RunDirectory();
        RunPlan plan = Plan();
        string planPath = Path.Combine(directory.Path, "plan.json");
        plan.Save(planPath);
        SavedRunResults expected = Results(plan);

        string savedPath = RunResultStore.Save(directory.Path, plan, expected);
        using (var envelope = JsonDocument.Parse(File.ReadAllBytes(savedPath)))
            await Assert
                .That(envelope.RootElement.GetProperty("payload").ValueKind)
                .IsEqualTo(JsonValueKind.Object);
        SavedRunResults loaded = RunResultStore.LoadLatest(directory.Path, plan)!;
        await Assert.That(File.Exists(savedPath)).IsTrue();
        await Assert.That(loaded.CommittedEventCount).IsEqualTo(expected.CommittedEventCount);
        await Assert
            .That(loaded.JournalCommitHash.AsSpan().SequenceEqual(expected.JournalCommitHash))
            .IsTrue();
        await Assert.That(loaded.Data.Games.Length).IsEqualTo(expected.Data.Games.Length);
        await Assert.That(loaded.Data.Games[0].Calls).IsEqualTo(expected.Data.Games[0].Calls);
        await Assert.That(File.Exists(Path.Combine(directory.Path, "events.bin"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(directory.Path, "boards.bin"))).IsFalse();

        string reportPath = RunResultStore.Regenerate(directory.Path);
        await Assert.That(Path.GetFileName(reportPath)).IsEqualTo("report.json");
        byte[] expectedReport = RunReport.Generate(
            plan,
            expected.Data,
            expected.BoardCommitHash,
            expected.JournalCommitHash,
            expected.Status,
            expected.Reason
        );
        await Assert
            .That(File.ReadAllBytes(reportPath).AsSpan().SequenceEqual(expectedReport))
            .IsTrue();
        await Assert.That(File.Exists(Path.Combine(directory.Path, "report.md"))).IsTrue();
        using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
        await Assert.That(report.RootElement.GetProperty("completedGames").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task SavedProvisionalMarkdownNamesItsJsonReport()
    {
        using var directory = new RunDirectory();
        RunPlan plan = Plan();
        plan.Save(Path.Combine(directory.Path, "plan.json"));
        SavedRunResults saved = Results(plan);
        RunResultStore.Save(
            directory.Path,
            plan,
            saved with
            {
                Status = RunStatus.Incomplete,
                Reason = RunStopReason.Deadline,
                Data = saved.Data with { Games = [] },
            }
        );

        string path = RunResultStore.Regenerate(directory.Path);
        string name = $"report.saved-{Convert.ToHexString(saved.JournalCommitHash)}.json";
        await Assert.That(Path.GetFileName(path)).IsEqualTo(name);
        await Assert
            .That(File.ReadAllText(Path.ChangeExtension(path, ".md")))
            .Contains($"in `{name}`.\n");
    }

    [Test]
    public async Task LoadRejectsWrongPlanAndChangedPayload()
    {
        using var directory = new RunDirectory();
        RunPlan plan = Plan();
        SavedRunResults saved = Results(plan);
        string path = RunResultStore.Save(directory.Path, plan, saved);
        RunPlan otherPlan = new(2, [Tiny], [StrategyId.P01], 1);

        await Assert
            .That(() => RunResultStore.Load(directory.Path, otherPlan, saved.JournalCommitHash))
            .Throws<InvalidDataException>();

        byte[] bytes = File.ReadAllBytes(path);
        bytes[^2] ^= 1;
        File.WriteAllBytes(path, bytes);
        await Assert
            .That(() => RunResultStore.Load(directory.Path, plan, saved.JournalCommitHash))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task LoadLatestSelectsLargestCommitAndRejectsConflictingTies()
    {
        using var directory = new RunDirectory();
        RunPlan plan = Plan();
        SavedRunResults earlier = Results(plan, 2, "journal-2"u8);
        SavedRunResults later = Results(plan, 5, "journal-5"u8);
        RunResultStore.Save(directory.Path, plan, earlier);
        RunResultStore.Save(directory.Path, plan, later);
        await Assert
            .That(
                RunResultStore
                    .LoadLatest(directory.Path, plan)!
                    .JournalCommitHash.AsSpan()
                    .SequenceEqual(later.JournalCommitHash)
            )
            .IsTrue();

        RunResultStore.Save(directory.Path, plan, Results(plan, 5, "other-journal-5"u8));
        await Assert
            .That(() => RunResultStore.LoadLatest(directory.Path, plan))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task VerifiedOlderResultStillDetectsChangedPayload()
    {
        using var directory = new RunDirectory();
        var plan = Plan();
        string path = RunResultStore.Save(directory.Path, plan, Results(plan, 2, "old"u8));
        RunResultStore.Save(directory.Path, plan, Results(plan, 10000, "new"u8));
        for (int i = 0; i < 2; i++)
            await Assert
                .That(RunResultStore.LoadLatest(directory.Path, plan)!.CommittedEventCount)
                .IsEqualTo(10000L);
        await Assert.That(File.Exists(path + ".verified")).IsTrue();
        var bytes = File.ReadAllBytes(path);
        bytes[^2] ^= 1;
        File.WriteAllBytes(path, bytes);
        await Assert
            .That(() => RunResultStore.LoadLatest(directory.Path, plan))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task LoadRejectsEnvelopePropertiesWithWrongJsonTypes()
    {
        using var directory = new RunDirectory();
        RunPlan plan = Plan();
        SavedRunResults saved = Results(plan);
        string path = Path.Combine(
            directory.Path,
            "result-" + Convert.ToHexString(saved.JournalCommitHash) + ".json"
        );
        File.WriteAllText(path, "{\"format\":23,\"payload\":[],\"checksum\":false}");
        await Assert
            .That(() => RunResultStore.Load(directory.Path, plan, saved.JournalCommitHash))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task LargeResultReaderChecksCanonicalPayloadWithoutAWholeFileSpan()
    {
        using var directory = new RunDirectory();
        var plan = Plan();
        var saved = Results(plan);
        string path = RunResultStore.Save(directory.Path, plan, saved);
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var read = RunResultStore.ReadLarge(file);
        await Assert
            .That(read.Data.Games[0].TraceHash.SequenceEqual(saved.Data.Games[0].TraceHash))
            .IsTrue();
        file.Position = file.Length - 3;
        file.WriteByte((byte)'!');
        file.Flush();
        await Assert.That(() => RunResultStore.ReadLarge(file)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task StreamedSaveMatchesCanonicalEnvelopeAndCanBeRepeated()
    {
        using var directory = new RunDirectory();
        RunPlan plan = Plan();
        SavedRunResults saved = Results(plan);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(saved);
        using var expected = new MemoryStream();
        using (var writer = new Utf8JsonWriter(expected))
        {
            writer.WriteStartObject();
            writer.WriteString("format", "schaleim-run-results/v1");
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payload);
            writer.WriteString("checksum", Convert.ToHexString(SHA256.HashData(payload)));
            writer.WriteEndObject();
        }
        string path = RunResultStore.Save(directory.Path, plan, saved);
        await Assert
            .That(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected.ToArray()))
            .IsTrue();
        await Assert.That(RunResultStore.Save(directory.Path, plan, saved)).IsEqualTo(path);
        await Assert
            .That(() =>
                RunResultStore.Save(directory.Path, plan, saved with { CommittedEventCount = 3 })
            )
            .Throws<InvalidDataException>();
        await Assert.That(Directory.GetFiles(directory.Path).Length).IsEqualTo(1);
    }

    [Test]
    public async Task MappedLoadChecksRawPayloadAndAcceptsEnvelopeFieldOrderAndWhitespace()
    {
        using var directory = new RunDirectory();
        RunPlan plan = Plan();
        SavedRunResults saved = Results(plan);
        string path = RunResultStore.Save(directory.Path, plan, saved);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
            saved,
            new JsonSerializerOptions { WriteIndented = true }
        );
        string checksum = Convert.ToHexString(SHA256.HashData(payload));
        string envelope =
            "{\"checksum\":\""
            + checksum
            + "\",\"payload\":"
            + Encoding.UTF8.GetString(payload)
            + ",\"format\":\"schaleim-run-results/v1\"} \n";
        File.WriteAllText(path, envelope);
        await Assert
            .That(
                RunResultStore
                    .Load(directory.Path, plan, saved.JournalCommitHash)!
                    .CommittedEventCount
            )
            .IsEqualTo(saved.CommittedEventCount);
        File.WriteAllText(
            path,
            envelope.Replace(
                "\"CommittedEventCount\": 2",
                "\"CommittedEventCount\": 3",
                StringComparison.Ordinal
            )
        );
        await Assert
            .That(() => RunResultStore.Load(directory.Path, plan, saved.JournalCommitHash))
            .Throws<InvalidDataException>();
        // A failed read must release the mapping and file handle before replacement.
        File.WriteAllText(path, envelope);
        await Assert
            .That(
                RunResultStore
                    .Load(directory.Path, plan, saved.JournalCommitHash)!
                    .CommittedEventCount
            )
            .IsEqualTo(saved.CommittedEventCount);
    }

    private static readonly Preset Tiny = new(
        "result-tiny"u8,
        new(1, 1, 1),
        new(1, 1, 0),
        new(1, 1, 0)
    );

    private static RunPlan Plan() => new(1, [Tiny], [StrategyId.P01], 1);

    private static SavedRunResults Results(
        RunPlan plan,
        long committedEventCount = 2,
        ReadOnlySpan<byte> journalContent = default
    )
    {
        byte[] boardHash = SHA256.HashData("board commit"u8);
        byte[] journalHash = SHA256.HashData(
            journalContent.IsEmpty ? "journal commit"u8 : journalContent
        );
        var data = new RunReportData(
            plan.Identity.ToArray(),
            [
                new(
                    new(0, 0, StrategyId.P01),
                    1,
                    0,
                    true,
                    false,
                    null,
                    null,
                    SHA256.HashData("trace"u8)
                ),
            ],
            [],
            [],
            0
        );
        return new(
            committedEventCount,
            boardHash,
            journalHash,
            RunStatus.Succeeded,
            RunStopReason.None,
            data
        );
    }

    private sealed class RunDirectory : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "SchaleImRunner-result-store-" + Guid.NewGuid().ToString("N")
            );

        public RunDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
