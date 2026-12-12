using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SchaleImRunner.Execution;

namespace SchaleImRunner.Storage;

public sealed record SavedRunResults(
    long CommittedEventCount,
    byte[] BoardCommitHash,
    byte[] JournalCommitHash,
    RunStatus Status,
    RunStopReason Reason,
    RunReportData Data
)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? HistoricalReportHash { get; init; }
}

public static class RunResultStore
{
    private const string Format = "schaleim-run-results/v1";
    private const string Prefix = "result-";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = false,
    };

    public static string Save(string directory, RunPlan plan, SavedRunResults saved)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(saved);
        Validate(plan, saved);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FileName(saved.JournalCommitHash));
        ReportPublisher.Publish(path, stream => Encode(stream, saved), long.MaxValue);
        return path;
    }

    public static SavedRunResults? Load(
        string directory,
        RunPlan plan,
        ReadOnlySpan<byte> journalHash
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNotEqual(journalHash.Length, 32, nameof(journalHash));
        string path = Path.Combine(directory, FileName(journalHash));
        if (!File.Exists(path))
            return null;
        using var file = File.OpenRead(path);
        return ReadValidated(file, plan, journalHash);
    }

    private static SavedRunResults ReadValidated(
        FileStream file,
        RunPlan plan,
        ReadOnlySpan<byte> journalHash
    )
    {
        var saved = ReadBounded(file);
        Validate(plan, saved);
        if (!saved.JournalCommitHash.AsSpan().SequenceEqual(journalHash))
            throw new InvalidDataException("Saved run result journal hash differs from its name.");
        return saved;
    }

    public static SavedRunResults? LoadLatest(string directory, RunPlan plan)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(plan);
        if (!Directory.Exists(directory))
            return null;
        SavedRunResults? latest = null;
        // Size is only a hint. Commit count and hash always decide which snapshot wins.
        foreach (
            var file in new DirectoryInfo(directory)
                .EnumerateFiles(Prefix + "*.json")
                .OrderByDescending(f => f.Length)
        )
        {
            string path = file.FullName;
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != Prefix.Length + 64)
                throw new InvalidDataException("Invalid saved run result filename.");
            byte[] journalHash;
            try
            {
                journalHash = Convert.FromHexString(name[Prefix.Length..]);
            }
            catch (FormatException error)
            {
                throw new InvalidDataException("Invalid saved run result filename.", error);
            }
            var saved = latest is null
                ? Load(directory, plan, journalHash)
                    ?? throw new InvalidDataException("Missing canonical result filename.")
                : LoadCandidate(path, plan, journalHash, latest.CommittedEventCount);
            if (saved is null)
                continue;
            if (
                latest is not null
                && saved.CommittedEventCount == latest.CommittedEventCount
                && !saved.JournalCommitHash.AsSpan().SequenceEqual(latest.JournalCommitHash)
            )
                throw new InvalidDataException(
                    "Saved run results have conflicting latest commits."
                );
            if (latest is null || saved.CommittedEventCount > latest.CommittedEventCount)
                latest = saved;
        }
        return latest;
    }

    // Cache only validated older snapshots. A hit still hashes the whole file and binds it to
    // this plan, filename, validation version and count. Ties always take the full validation path.
    private static SavedRunResults? LoadCandidate(
        string path,
        RunPlan plan,
        byte[] journalHash,
        long latestCount
    )
    {
        using var file = File.OpenRead(path);
        string index = path + ".verified";
        Span<byte> receipt = stackalloc byte[40];
        try
        {
            if (File.Exists(index))
            {
                using var input = File.OpenRead(index);
                if (input.Length == receipt.Length)
                {
                    input.ReadExactly(receipt);
                    long count = BinaryPrimitives.ReadInt64LittleEndian(receipt);
                    if (
                        count >= 0
                        && count < latestCount
                        && receipt[8..].SequenceEqual(Stamp(file, plan, journalHash, count))
                    )
                        return null;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* Optional cache miss. */
        }
        var saved = ReadValidated(file, plan, journalHash);
        if (saved.CommittedEventCount < latestCount)
        {
            BinaryPrimitives.WriteInt64LittleEndian(receipt, saved.CommittedEventCount);
            Stamp(file, plan, journalHash, saved.CommittedEventCount).CopyTo(receipt[8..]);
            try
            {
                using var output = new FileStream(
                    index,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                );
                output.Write(receipt);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* Results never depend on cache publication. */
            }
        }
        return saved;
    }

    private static byte[] Stamp(FileStream file, RunPlan plan, byte[] journalHash, long count)
    {
        file.Position = 0;
        Span<byte> fields = stackalloc byte[8 + 32 * 3];
        BinaryPrimitives.WriteInt64LittleEndian(fields, count);
        plan.Identity.CopyTo(fields[8..]);
        journalHash.CopyTo(fields[40..]);
        SHA256.HashData(file, fields[72..]);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("schaleim-result-validation/v1"u8);
        hash.AppendData(fields);
        return hash.GetHashAndReset();
    }

    public static string Regenerate(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        using var runLock = new FileStream(
            Path.Combine(directory, "run.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
        RunPlan plan = RunPlan.Read(Path.Combine(directory, "plan.json"));
        SavedRunResults saved =
            LoadLatest(directory, plan)
            ?? throw new FileNotFoundException("No saved run results exist.", directory);
        byte[] report = RunReport.Generate(
            plan,
            saved.Data,
            saved.BoardCommitHash,
            saved.JournalCommitHash,
            saved.Status,
            saved.Reason
        );
        return PublishReport(directory, saved, report);
    }

    internal static string PublishReport(string directory, SavedRunResults saved, byte[] report)
    {
        string reportName = "report";
        if (saved.HistoricalReportHash is { } originalHash)
        {
            string historicalPath = Path.Combine(directory, "report.json");
            if (File.Exists(historicalPath))
            {
                using var source = File.OpenRead(historicalPath);
                if (!SHA256.HashData(source).AsSpan().SequenceEqual(originalHash))
                    throw new InvalidDataException(
                        "Historical final report has changed since recovery."
                    );
            }
            reportName += ".recovered-" + Convert.ToHexString(saved.JournalCommitHash);
        }
        else if (saved.Status != RunStatus.Succeeded)
            reportName += ".saved-" + Convert.ToHexString(saved.JournalCommitHash);
        string jsonName = reportName + ".json";
        string path = Path.Combine(directory, jsonName);
        ReportPublisher.Publish(path, report);
        string markdownPath = Path.Combine(directory, reportName + ".md");
        var markdown = RunReportMarkdown.Generate(report, jsonName);
        // Preserve old recovered reports only when their complete bytes match the previous renderer.
        if (File.Exists(markdownPath) && saved.Data.Attempts.Any(a => a.PlaySeconds is null))
        {
            var legacy = RunReportMarkdown.Generate(report, jsonName, legacyTiming: true);
            if (
                new FileInfo(markdownPath).Length == legacy.Length
                && File.ReadAllBytes(markdownPath).AsSpan().SequenceEqual(legacy)
            )
                markdown = legacy;
        }
        ReportPublisher.Publish(markdownPath, markdown);
        return path;
    }

    internal static byte[] CheckHistoricalReport(string path, byte[] reconstructed)
    {
        byte[] original = File.ReadAllBytes(path);
        try
        {
            var observed = Comparable(original);
            if (JsonNode.DeepEquals(observed, Comparable(reconstructed)))
                return SHA256.HashData(original);
        }
        catch (Exception error)
            when (error
                    is JsonException
                        or InvalidOperationException
                        or FormatException
                        or OverflowException
                        or ArgumentException
            )
        {
            throw new InvalidDataException("Historical final report is malformed.", error);
        }
        throw new InvalidDataException(
            "Historical final report differs from replayed measurements."
        );

        static JsonObject Comparable(byte[] bytes)
        {
            var root =
                JsonNode.Parse(bytes) as JsonObject
                ?? throw new InvalidDataException("Expected a final report.");
            if (!root.Remove("timingTotals") || root["presets"] is not JsonArray presets)
                throw new InvalidDataException("Incomplete historical report.");
            RemoveAttemptTimes(root);
            foreach (var preset in presets)
            {
                if (preset?["strategies"] is not JsonArray strategies)
                    throw new InvalidDataException("Missing strategy reports.");
                foreach (var strategy in strategies)
                    RemoveAttemptTimes(strategy);
            }
            return root;
        }

        static void RemoveAttemptTimes(JsonNode? entry)
        {
            if (entry?["attempts"] is not JsonObject attempts)
                throw new InvalidDataException("Missing attempt report.");
            foreach (
                string name in new[]
                {
                    "unknownElapsed",
                    "preparationSeconds",
                    "playSeconds",
                    "allPreparationSeconds",
                    "allPlaySeconds",
                    "failedPreparationSeconds",
                    "failedPlaySeconds",
                    "interruptedPreparationSeconds",
                    "interruptedPlaySeconds",
                }
            )
                if (!attempts.Remove(name))
                    throw new InvalidDataException(
                        "Historical report lacks attempt timing fields."
                    );
        }
    }

    private static void Encode(Stream stream, SavedRunResults saved)
    {
        stream.Write("{\"format\":\"schaleim-run-results/v1\",\"payload\":"u8);
        using var hash = SHA256.Create();
        using (
            var payload = new CryptoStream(stream, hash, CryptoStreamMode.Write, leaveOpen: true)
        )
            JsonSerializer.Serialize(payload, saved, Json);
        stream.Write(",\"checksum\":\""u8);
        stream.Write(System.Text.Encoding.ASCII.GetBytes(Convert.ToHexString(hash.Hash!)));
        stream.Write("\"}"u8);
    }

    private static SavedRunResults Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            ReadOnlySpan<byte> payload = ReadPayload(bytes, out string format, out string checksum);
            if (format != Format)
                throw new InvalidDataException("Unsupported saved run result format.");
            byte[] expected = Convert.FromHexString(checksum);
            if (
                expected.Length != 32
                || !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(payload))
            )
                throw new InvalidDataException("Saved run result checksum differs.");
            return JsonSerializer.Deserialize<SavedRunResults>(payload, Json)
                ?? throw new InvalidDataException("Saved run result payload is empty.");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception error)
            when (error
                    is JsonException
                        or FormatException
                        or KeyNotFoundException
                        or ArgumentException
                        or InvalidOperationException
                        or OverflowException
            )
        {
            throw new InvalidDataException("Saved run result is malformed.", error);
        }
    }

    private static ReadOnlySpan<byte> ReadPayload(
        ReadOnlySpan<byte> envelope,
        out string format,
        out string checksum
    )
    {
        var reader = new Utf8JsonReader(envelope);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("Saved run result envelope is not an object.");
        ReadOnlySpan<byte> payload = default;
        format = string.Empty;
        checksum = string.Empty;
        bool hasFormat = false,
            hasChecksum = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new InvalidDataException("Saved run result envelope is malformed.");
            string name = reader.GetString()!;
            if (!reader.Read())
                throw new InvalidDataException("Saved run result envelope is incomplete.");
            switch (name)
            {
                case "format":
                    if (hasFormat || reader.TokenType != JsonTokenType.String)
                        throw new InvalidDataException("Saved run result format is malformed.");
                    format = reader.GetString()!;
                    hasFormat = true;
                    break;
                case "payload":
                    if (!payload.IsEmpty || reader.TokenType != JsonTokenType.StartObject)
                        throw new InvalidDataException("Saved run result payload is malformed.");
                    long start = reader.TokenStartIndex;
                    reader.Skip();
                    payload = envelope.Slice(
                        (int)start,
                        checked((int)(reader.BytesConsumed - start))
                    );
                    break;
                case "checksum":
                    if (hasChecksum || reader.TokenType != JsonTokenType.String)
                        throw new InvalidDataException("Saved run result checksum is malformed.");
                    checksum = reader.GetString()!;
                    hasChecksum = true;
                    break;
                default:
                    throw new InvalidDataException(
                        "Saved run result envelope has an unknown field."
                    );
            }
        }
        if (
            reader.TokenType != JsonTokenType.EndObject
            || reader.Read()
            || !hasFormat
            || !hasChecksum
            || payload.IsEmpty
        )
            throw new InvalidDataException("Saved run result envelope is incomplete.");
        return payload;
    }

    // Beyond Span's length limit only the canonical envelope written by Encode is accepted.
    internal static SavedRunResults ReadLarge(FileStream file)
    {
        ReadOnlySpan<byte> header = "{\"format\":\"schaleim-run-results/v1\",\"payload\":"u8;
        ReadOnlySpan<byte> marker = ",\"checksum\":\""u8;
        int footerSize = marker.Length + 64 + 2;
        long length = file.Length - header.Length - footerSize;
        if (length <= 0)
            throw new InvalidDataException("Missing large result payload.");
        Span<byte> prefix = stackalloc byte[header.Length],
            footer = stackalloc byte[footerSize];
        file.Position = 0;
        file.ReadExactly(prefix);
        file.Position = file.Length - footerSize;
        file.ReadExactly(footer);
        if (
            !prefix.SequenceEqual(header)
            || !footer.StartsWith(marker)
            || !footer.EndsWith("\"}"u8)
        )
            throw new InvalidDataException("Invalid large result envelope.");
        using var mapping = MemoryMappedFile.CreateFromFile(
            file,
            null,
            0,
            MemoryMappedFileAccess.Read,
            HandleInheritability.None,
            leaveOpen: true
        );
        using var payload = mapping.CreateViewStream(
            header.Length,
            length,
            MemoryMappedFileAccess.Read
        );
        Span<byte> hex = stackalloc byte[64];
        if (
            !Convert.TryToHexString(SHA256.HashData(payload), hex, out _)
            || !hex.SequenceEqual(footer.Slice(marker.Length, 64))
        )
            throw new InvalidDataException("Large result checksum differs.");
        payload.Position = 0;
        try
        {
            return JsonSerializer.Deserialize<SavedRunResults>(payload, Json)
                ?? throw new InvalidDataException("Missing large result.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Large result payload is malformed.", error);
        }
    }

    private static unsafe SavedRunResults ReadBounded(FileStream file)
    {
        file.Position = 0;
        if (file.Length > int.MaxValue)
            return ReadLarge(file);
        if (file.Length < 1)
            throw new InvalidDataException("Invalid saved run result size.");
        using var mapping = MemoryMappedFile.CreateFromFile(
            file,
            null,
            0,
            MemoryMappedFileAccess.Read,
            HandleInheritability.None,
            leaveOpen: true
        );
        using var view = mapping.CreateViewAccessor(0, file.Length, MemoryMappedFileAccess.Read);
        byte* pointer = null;
        try
        {
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            return Decode(
                new ReadOnlySpan<byte>(pointer + view.PointerOffset, checked((int)file.Length))
            );
        }
        finally
        {
            if (pointer is not null)
                view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static void Validate(RunPlan plan, SavedRunResults saved)
    {
        if (
            saved.CommittedEventCount < 0
            || (
                saved.HistoricalReportHash is not null
                && (saved.HistoricalReportHash.Length != 32 || saved.Status != RunStatus.Succeeded)
            )
            || saved.BoardCommitHash is not { Length: 32 }
            || saved.JournalCommitHash is not { Length: 32 }
            || saved.Data is null
            || saved.Data.PlanIdentity is not { Length: 32 }
            || !saved.Data.PlanIdentity.AsSpan().SequenceEqual(plan.Identity)
            || saved.Data.Games is null
            || saved.Data.Attempts is null
            || saved.Data.Segments is null
        )
            throw new InvalidDataException("Saved run results do not match this plan or status.");
        try
        {
            _ = RunReport.Validate(
                plan,
                saved.Data,
                saved.BoardCommitHash,
                saved.JournalCommitHash,
                saved.Status,
                saved.Reason
            );
        }
        catch (Exception error)
            when (error is ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException("Saved run result data is invalid.", error);
        }
    }

    private static string FileName(ReadOnlySpan<byte> hash) =>
        Prefix + Convert.ToHexString(hash) + ".json";
}
