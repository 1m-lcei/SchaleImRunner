using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Execution;

public static class RunReport
{
    private const double ConfidenceZ = 1.95996398454;

    public static byte[] Generate(
        RunPlan plan,
        ReplaySnapshot snapshot,
        ReadOnlySpan<byte> boardCommitHash,
        ReadOnlySpan<byte> journalCommitHash,
        RunStatus status,
        RunStopReason reason = RunStopReason.None
    )
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Generate(
            plan,
            RunReportData.FromReplay(snapshot),
            boardCommitHash,
            journalCommitHash,
            status,
            reason
        );
    }

    internal static (GameIndex Games, int Completed) Validate(
        RunPlan plan,
        RunReportData data,
        ReadOnlySpan<byte> boardCommitHash,
        ReadOnlySpan<byte> journalCommitHash,
        RunStatus status,
        RunStopReason reason
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(data);
        if (
            data.PlanIdentity is null
            || data.Games is null
            || data.Attempts is null
            || data.Segments is null
            || data.HistoricalFailures < 0
        )
            throw new InvalidDataException("Report data contains missing or invalid fields.");
        var games = new GameIndex(plan, data.Games);
        foreach (var game in data.Games)
        {
            if (
                game is null
                || !ValidKey(plan, game.Key)
                || game.TraceHash is null
                || game.TraceHash.Length != 32
                || game.Calls is < 0 or > 45
                || game.Misses < 0
                || game.Misses > game.Calls
                || !games.TryAdd(game)
            )
                throw new InvalidDataException("Invalid or duplicate game result.");
        }
        var attemptKeys = new HashSet<(GameKey, Guid)>(data.Attempts.Length);
        double attemptPreparation = 0,
            attemptPlay = 0;
        foreach (var attempt in data.Attempts)
        {
            if (
                attempt is null
                || !ValidKey(plan, attempt.Key)
                || !attemptKeys.Add((attempt.Key, attempt.Segment))
                || !ValidTime(attempt.PreparationSeconds, ref attemptPreparation)
                || !ValidTime(attempt.PlaySeconds, ref attemptPlay)
                || !Enum.IsDefined(attempt.Reason)
                || (attempt.Completed != (attempt.Reason == RunStopReason.None))
            )
                ThrowInvalidGameAttemptMetadata();
        }
        var segmentKeys = new HashSet<Guid>();
        double preparation = 0,
            replay = 0,
            play = 0,
            cleanup = 0;
        foreach (var segment in data.Segments)
        {
            if (
                segment is null
                || !segmentKeys.Add(segment.Segment)
                || !ValidTime(segment.PreparationSeconds, ref preparation)
                || !ValidTime(segment.InitialReplaySeconds, ref replay)
                || !ValidTime(segment.PlaySeconds, ref play)
                || !ValidTime(segment.CleanupSeconds, ref cleanup)
                || !Enum.IsDefined(segment.Reason)
            )
                ThrowInvalidSegmentTimingMetadata();
        }
        if (
            !data.PlanIdentity.AsSpan().SequenceEqual(plan.Identity)
            || boardCommitHash.Length != 32
            || journalCommitHash.Length != 32
        )
            throw new ArgumentException(
                "The matching plan identity and committed hashes are required."
            );
        _ = StatusName(status);
        _ = ReasonName(reason);
        if (RunEvents.StatusFor(reason) != status)
            throw new ArgumentException("Run status and stop reason disagree.");
        int completed = 0;
        foreach (var game in data.Games)
        {
            GameKey key = game.Key;
            int area = plan.Presets[key.PresetIndex].Area;
            if (
                game.Calls - game.Misses > area
                || (
                    game.B2Reached
                        ? game.W2Star is not (>= 2 and <= 23)
                            || game.M2 is < 0
                            || game.M2 > game.Misses
                        : game.W2Star is not null || game.M2 is not null
                )
            )
                throw new InvalidDataException("Game measurements are inconsistent.");
            if (!game.Terminal)
                continue;
            if (
                game.Calls < 0
                || game.Calls > 45
                || game.Misses < 0
                || game.Calls != area + game.Misses
            )
                throw new InvalidDataException("Terminal cost violates C=A+M.");
            if (
                game.B2Reached
                    ? game.M2 is not (>= 0 and <= 45) || game.W2Star is not (>= 2 and <= 23)
                    : game.M2 is not null || game.W2Star is not null
            )
                throw new InvalidDataException("Terminal endgame measurements are inconsistent.");
            completed++;
        }
        if (status == RunStatus.Succeeded && completed != plan.PlannedGames)
            ThrowHelper.ThrowIfInvalidOperation(
                "Success requires a terminal result for every planned game."
            );

        return (games, completed);
    }

    public static byte[] Generate(
        RunPlan plan,
        RunReportData data,
        ReadOnlySpan<byte> boardCommitHash,
        ReadOnlySpan<byte> journalCommitHash,
        RunStatus status,
        RunStopReason reason = RunStopReason.None
    )
    {
        var (games, completed) = Validate(
            plan,
            data,
            boardCommitHash,
            journalCommitHash,
            status,
            reason
        );
        var attemptsByCell = data.Attempts.ToLookup(a => (a.Key.PresetIndex, a.Key.Strategy));
        var gamesByCell = data.Games.ToLookup(g => (g.Key.PresetIndex, g.Key.Strategy));
        byte[] digest = LogicalDigest(plan, games);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("format"u8, "schaleim-run-report/v1"u8);
            writer.WriteString("semanticId"u8, plan.SemanticId);
            WriteHash(writer, "planIdentity"u8, plan.Identity);
            WriteHash(writer, "boardCommitHash"u8, boardCommitHash);
            WriteHash(writer, "journalCommitHash"u8, journalCommitHash);
            writer.WriteString("status"u8, StatusName(status));
            writer.WriteString("reason"u8, ReasonName(reason));
            writer.WriteBoolean("provisional"u8, status != RunStatus.Succeeded);
            writer.WriteNumber("plannedGames"u8, plan.PlannedGames);
            writer.WriteNumber("completedGames"u8, completed);
            writer.WriteNumber("historicalFailures"u8, data.HistoricalFailures);
            WriteHash(writer, "logicalDigest"u8, digest);
            writer.WriteStartArray("presets"u8);
            for (int p = 0; p < plan.Presets.Length; p++)
            {
                // Sparse interrupted runs may have visited only a handful of the planned ordinals.
                IEnumerable<int> ordinals =
                    games.Count == plan.PlannedGames
                        ? Enumerable.Range(0, plan.BoardsPerPreset)
                        : plan
                            .Strategies.SelectMany(s => gamesByCell[(p, s)])
                            .Where(g => g.Terminal)
                            .Select(g => g.Key.Ordinal)
                            .Distinct()
                            .Order()
                            .ToArray();
                var common = new List<int>();
                foreach (int ordinal in ordinals)
                {
                    bool all = true;
                    foreach (var strategy in plan.Strategies)
                        all &=
                            games.TryGetValue(new(p, ordinal, strategy), out var game)
                            && game.Terminal;
                    if (all)
                        common.Add(ordinal);
                }
                writer.WriteStartObject();
                writer.WriteString("preset"u8, plan.Presets[p].Id);
                writer.WriteNumber("plannedOrdinals"u8, plan.BoardsPerPreset);
                writer.WriteNumber("commonCompletedCount"u8, common.Count);
                writer.WriteStartArray("commonCompletedOrdinals"u8);
                foreach (int ordinal in common)
                    writer.WriteNumberValue(ordinal);
                writer.WriteEndArray();
                writer.WriteStartArray("strategies"u8);
                foreach (var strategy in plan.Strategies)
                {
                    var stats = new Statistics();
                    foreach (var game in gamesByCell[(p, strategy)])
                        if (game.Terminal)
                            stats.Add(game);
                    writer.WriteStartObject();
                    writer.WriteString("strategy"u8, StrategyDefinitions.Name(strategy));
                    writer.WriteNumber("planned"u8, plan.BoardsPerPreset);
                    stats.Write(writer);
                    WriteAttempts(
                        writer,
                        plan.BoardsPerPreset,
                        gamesByCell[(p, strategy)],
                        attemptsByCell[(p, strategy)]
                    );
                    bool hasP01 = plan.Strategies.Contains(StrategyId.P01);
                    long callDifference = 0,
                        missDifference = 0;
                    var callDiffs = new List<int>();
                    var missDiffs = new List<int>();
                    var d2Diffs = new List<int>();
                    if (hasP01)
                        foreach (int ordinal in ordinals)
                        {
                            if (
                                !games.TryGetValue(new(p, ordinal, strategy), out var paired)
                                || !paired.Terminal
                                || !games.TryGetValue(
                                    new(p, ordinal, StrategyId.P01),
                                    out var reference
                                )
                                || !reference.Terminal
                            )
                                continue;
                            callDiffs.Add(paired.Calls - reference.Calls);
                            missDiffs.Add(paired.Misses - reference.Misses);
                            d2Diffs.Add(D2(paired) - D2(reference));
                            callDifference = checked(
                                callDifference + paired.Calls - reference.Calls
                            );
                            missDifference = checked(
                                missDifference + paired.Misses - reference.Misses
                            );
                        }
                    writer.WriteStartObject("pairedP01"u8);
                    writer.WriteNumber("count"u8, callDiffs.Count);
                    writer.WriteString("differenceSign", "strategy - P01");
                    writer.WriteString("confidenceIntervalMethod", "normal approximation");
                    writer.WriteNumber("confidenceZ", ConfidenceZ);
                    if (hasP01)
                    {
                        writer.WriteNumber("callDifferenceSum"u8, callDifference);
                        writer.WriteNumber("missDifferenceSum"u8, missDifference);
                    }
                    else
                    {
                        writer.WriteNull("callDifferenceSum"u8);
                        writer.WriteNull("missDifferenceSum"u8);
                    }
                    Mean(writer, "meanCallDifference"u8, callDifference, callDiffs.Count);
                    Mean(writer, "meanMissDifference"u8, missDifference, callDiffs.Count);
                    WriteDifference(writer, "calls", callDiffs);
                    WriteDifference(writer, "misses", missDiffs);
                    WriteDifference(writer, "d2", d2Diffs);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            WriteAttempts(writer, plan.PlannedGames, data.Games, data.Attempts);
            WriteTiming(writer, data);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private sealed class Statistics
    {
        private readonly int[] m2Values = new int[46],
            w2Values = new int[24],
            d2Values = new int[22];
        private readonly int[] calls = new int[46],
            misses = new int[46];
        private int count,
            b2;
        private long callSum,
            missSum,
            m2Sum,
            w2Sum,
            d2Sum;

        public void Add(GameResult game)
        {
            count++;
            calls[game.Calls]++;
            misses[game.Misses]++;
            callSum = checked(callSum + game.Calls);
            missSum = checked(missSum + game.Misses);
            d2Values[D2(game)]++;
            if (!game.B2Reached)
                return;
            m2Values[game.M2!.Value]++;
            w2Values[game.W2Star!.Value]++;
            b2++;
            m2Sum = checked(m2Sum + game.M2!.Value);
            w2Sum = checked(w2Sum + game.W2Star!.Value);
            d2Sum = checked(d2Sum + game.W2Star.Value - 2);
        }

        public void Write(Utf8JsonWriter writer)
        {
            writer.WriteNumber("completed"u8, count);
            writer.WriteNumber("callsSum"u8, callSum);
            writer.WriteNumber("missesSum"u8, missSum);
            Mean(writer, "meanCalls"u8, callSum, count);
            Mean(writer, "meanMisses"u8, missSum, count);
            Histogram(writer, "callsHistogram"u8, calls);
            Histogram(writer, "missesHistogram"u8, misses);
            writer.WriteNumber("b2Count"u8, b2);
            Mean(writer, "b2Frequency"u8, b2, count);
            writer.WriteNumber("m2Sum"u8, m2Sum);
            Mean(writer, "conditionalMeanM2"u8, m2Sum, b2);
            writer.WriteNumber("w2StarSum"u8, w2Sum);
            Mean(writer, "conditionalMeanW2Star"u8, w2Sum, b2);
            writer.WriteNumber("d2Sum"u8, d2Sum);
            Mean(writer, "meanD2"u8, d2Sum, count);
            Distribution(writer, "callsDistribution", calls, confidenceInterval: true);
            Distribution(writer, "missesDistribution", misses);
            Distribution(writer, "m2Distribution", m2Values);
            Distribution(writer, "m2Plus2Distribution", m2Values, 2);
            Distribution(writer, "w2StarDistribution", w2Values);
            Distribution(writer, "d2Distribution", d2Values);
            writer.WriteStartArray("missTailProbabilities");
            for (int i = 0; i < misses.Length; i++)
            {
                if (count == 0)
                    writer.WriteNullValue();
                else
                    writer.WriteNumberValue((double)misses.Skip(i).Sum() / count);
            }
            writer.WriteEndArray();
        }
    }

    private static int D2(GameResult g) => g.B2Reached ? g.W2Star!.Value - 2 : 0;

    private static void Distribution(
        Utf8JsonWriter w,
        string name,
        int[] histogram,
        int offset = 0,
        bool confidenceInterval = false
    )
    {
        int count = 0,
            max = -1;
        long sum = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            count += histogram[i];
            sum += (long)(i + offset) * histogram[i];
            if (histogram[i] != 0)
                max = i;
        }
        w.WriteStartObject(name);
        w.WriteNumber("n", count);
        if (count == 0)
        {
            foreach (string k in new[] { "mean", "p95", "p99", "cvar95", "cvar99", "max" })
                w.WriteNull(k);
        }
        else
        {
            w.WriteNumber("mean", (double)sum / count);
            w.WriteNumber("p95", Quantile(histogram, (int)Math.Ceiling(count * .95)) + offset);
            w.WriteNumber("p99", Quantile(histogram, (int)Math.Ceiling(count * .99)) + offset);
            w.WriteNumber("cvar95", Tail(histogram, count, .05, offset));
            w.WriteNumber("cvar99", Tail(histogram, count, .01, offset));
            w.WriteNumber("max", max + offset);
        }
        if (confidenceInterval)
        {
            w.WriteString("confidenceIntervalMethod", "normal approximation");
            w.WriteNumber("confidenceZ", ConfidenceZ);
            if (count < 2)
            {
                w.WriteNull("sampleSd");
                w.WriteNull("ci95Lower");
                w.WriteNull("ci95Upper");
            }
            else
            {
                double mean = (double)sum / count,
                    squared = 0;
                for (int i = 0; i < histogram.Length; i++)
                    squared += histogram[i] * (i + offset - mean) * (i + offset - mean);
                double sd = Math.Sqrt(squared / (count - 1));
                double margin = ConfidenceZ * sd / Math.Sqrt(count);
                w.WriteNumber("sampleSd", sd);
                w.WriteNumber("ci95Lower", mean - margin);
                w.WriteNumber("ci95Upper", mean + margin);
            }
        }
        w.WriteStartArray("histogram");
        if (count > 0)
        {
            for (int i = 0; i < offset; i++)
                w.WriteNumberValue(0);
            for (int i = 0; i <= max; i++)
                w.WriteNumberValue(histogram[i]);
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static int Quantile(int[] histogram, int rank)
    {
        for (int i = 0; i < histogram.Length; i++)
        {
            rank -= histogram[i];
            if (rank <= 0)
                return i;
        }
        return ThrowHelper.ThrowIfInvalidOperation<int>(
            "Distribution rank exceeds its population."
        );
    }

    private static double Tail(int[] histogram, int count, double f, int offset)
    {
        double mass = count * f,
            left = mass,
            sum = 0;
        for (int i = histogram.Length - 1; i >= 0 && left > 0; i--)
        // Keep the original observation-by-observation floating-point accumulation.
        for (int n = histogram[i]; n > 0 && left > 0; n--)
        {
            double weight = Math.Min(1, left);
            sum += weight * (i + offset);
            left -= weight;
        }
        return sum / mass;
    }

    private static void WriteDifference(Utf8JsonWriter w, string name, List<int> a)
    {
        w.WriteStartObject(name);
        w.WriteNumber("n", a.Count);
        if (a.Count == 0)
            w.WriteNull("mean");
        else
            w.WriteNumber("mean", a.Average());
        if (a.Count < 2)
        {
            w.WriteNull("sampleSd");
            w.WriteNull("ci95Lower");
            w.WriteNull("ci95Upper");
        }
        else
        {
            double mean = a.Average(),
                sd = Math.Sqrt(a.Sum(x => (x - mean) * (x - mean)) / (a.Count - 1)),
                margin = ConfidenceZ * sd / Math.Sqrt(a.Count);
            w.WriteNumber("sampleSd", sd);
            w.WriteNumber("ci95Lower", mean - margin);
            w.WriteNumber("ci95Upper", mean + margin);
        }
        w.WriteEndObject();
    }

    [DoesNotReturn]
    private static void ThrowInvalidGameAttemptMetadata() =>
        throw new InvalidDataException("Invalid or duplicate game attempt.");

    [DoesNotReturn]
    private static void ThrowInvalidSegmentTimingMetadata() =>
        throw new InvalidDataException("Invalid or duplicate segment timing.");

    private static bool ValidKey(RunPlan plan, GameKey key) =>
        key.PresetIndex >= 0
        && key.PresetIndex < plan.Presets.Length
        && key.Ordinal >= 0
        && key.Ordinal < plan.BoardsPerPreset
        && plan.Strategies.Contains(key.Strategy);

    private static bool ValidTime(double? time, ref double total) =>
        time is null || (time.Value >= 0 && double.IsFinite(total += time.Value));

    private static void WriteAttempts(
        Utf8JsonWriter w,
        int planned,
        IEnumerable<GameResult> gameSource,
        IEnumerable<GameAttempt> attemptSource
    )
    {
        var boards = new Dictionary<GameKey, BoardAttempts>(
            gameSource.TryGetNonEnumeratedCount(out int capacity) ? capacity : 0
        );
        foreach (var game in gameSource)
            boards.Add(game.Key, new(game.Terminal, false, RunStopReason.None));
        int completed = 0,
            failed = 0,
            interrupted = 0,
            retries = 0,
            unknownElapsed = 0;
        var failureCategories = new SortedDictionary<RunStopReason, int>();
        foreach (var attempt in attemptSource)
        {
            boards.TryGetValue(attempt.Key, out var board);
            if (board.HasAttempt)
                retries++;
            boards[attempt.Key] = new(board.Completed, true, attempt.Reason);
            if (attempt.Completed)
                completed++;
            else
            {
                if (RunEvents.StatusFor(attempt.Reason) == RunStatus.Failed)
                    failed++;
                else
                    interrupted++;
                failureCategories.TryGetValue(attempt.Reason, out int count);
                failureCategories[attempt.Reason] = count + 1;
            }
            if (attempt.PreparationSeconds is null || attempt.PlaySeconds is null)
                unknownElapsed++;
        }
        int completedBoards = 0,
            failedBoards = 0,
            interruptedBoards = 0;
        foreach (var board in boards.Values)
        {
            if (board.Completed)
                completedBoards++;
            else if (board.HasAttempt && RunEvents.StatusFor(board.LastReason) == RunStatus.Failed)
                failedBoards++;
            else
                // Replayed partial games can predate attempt timing history.
                interruptedBoards++;
        }
        w.WriteStartObject("attempts");
        w.WriteNumber("completed", completed);
        w.WriteNumber("failed", failed);
        w.WriteNumber("interrupted", interrupted);
        w.WriteNumber("completedBoards", completedBoards);
        w.WriteNumber("failedBoards", failedBoards);
        w.WriteNumber("interruptedBoards", interruptedBoards);
        w.WriteNumber("unrun", planned - boards.Count);
        w.WriteNumber("retries", retries);
        w.WriteNumber("unknownElapsed", unknownElapsed);
        w.WriteStartObject("failureCategories");
        foreach (var (category, count) in failureCategories)
            w.WriteNumber(category.ToString(), count);
        w.WriteEndObject();
        TimeDistribution(
            w,
            "preparationSeconds",
            attemptSource.Where(a => a.Completed).Select(a => a.PreparationSeconds)
        );
        TimeDistribution(
            w,
            "playSeconds",
            attemptSource.Where(a => a.Completed).Select(a => a.PlaySeconds)
        );
        TimeDistribution(
            w,
            "allPreparationSeconds",
            attemptSource.Select(a => a.PreparationSeconds)
        );
        TimeDistribution(w, "allPlaySeconds", attemptSource.Select(a => a.PlaySeconds));
        TimeDistribution(
            w,
            "failedPreparationSeconds",
            attemptSource
                .Where(a => !a.Completed && RunEvents.StatusFor(a.Reason) == RunStatus.Failed)
                .Select(a => a.PreparationSeconds)
        );
        TimeDistribution(
            w,
            "failedPlaySeconds",
            attemptSource
                .Where(a => !a.Completed && RunEvents.StatusFor(a.Reason) == RunStatus.Failed)
                .Select(a => a.PlaySeconds)
        );
        TimeDistribution(
            w,
            "interruptedPreparationSeconds",
            attemptSource
                .Where(a => !a.Completed && RunEvents.StatusFor(a.Reason) != RunStatus.Failed)
                .Select(a => a.PreparationSeconds)
        );
        TimeDistribution(
            w,
            "interruptedPlaySeconds",
            attemptSource
                .Where(a => !a.Completed && RunEvents.StatusFor(a.Reason) != RunStatus.Failed)
                .Select(a => a.PlaySeconds)
        );
        w.WriteEndObject();
    }

    private readonly record struct BoardAttempts(
        bool Completed,
        bool HasAttempt,
        RunStopReason LastReason
    );

    private static void WriteTiming(Utf8JsonWriter w, RunReportData d)
    {
        w.WriteStartObject("timingTotals");
        w.WriteNumber("preparationSeconds", d.Segments.Sum(s => s.PreparationSeconds));
        w.WriteNumber("initialReplaySeconds", d.Segments.Sum(s => s.InitialReplaySeconds));
        w.WriteNumber("playSeconds", d.Segments.Sum(s => s.PlaySeconds));
        w.WriteNumber("cleanupSeconds", d.Segments.Sum(s => s.CleanupSeconds));
        w.WriteNumber("segments", d.Segments.Length);
        w.WriteNumber("resumedSegments", d.Segments.Count(s => s.Resumed));
        var knownSegments = d.Segments.Select(s => s.Segment).ToHashSet();
        w.WriteNumber(
            "unknownAttemptSegments",
            d.Attempts.Select(a => a.Segment).Distinct().Count(s => !knownSegments.Contains(s))
        );
        w.WriteEndObject();
    }

    private static void TimeDistribution(Utf8JsonWriter w, string name, IEnumerable<double?> source)
    {
        var a = new List<double>(source.TryGetNonEnumeratedCount(out int capacity) ? capacity : 0);
        int unknown = 0;
        foreach (double? value in source)
            if (value.HasValue)
                a.Add(value.Value);
            else
                unknown++;
        a.Sort();
        w.WriteStartObject(name);
        w.WriteNumber("n", a.Count);
        w.WriteNumber("unknown", unknown);
        w.WriteNumber("knownSeconds", a.Sum());
        if (a.Count == 0)
        {
            w.WriteNull("mean");
            w.WriteNull("p95");
            w.WriteNull("p99");
            w.WriteNull("max");
        }
        else
        {
            w.WriteNumber("mean", a.Average());
            w.WriteNumber("p95", a[(int)Math.Ceiling(a.Count * .95) - 1]);
            w.WriteNumber("p99", a[(int)Math.Ceiling(a.Count * .99) - 1]);
            w.WriteNumber("max", a[^1]);
        }
        w.WriteEndObject();
    }

    private static void Histogram(Utf8JsonWriter writer, ReadOnlySpan<byte> name, int[] histogram)
    {
        writer.WriteStartArray(name);
        foreach (int count in histogram)
            writer.WriteNumberValue(count);
        writer.WriteEndArray();
    }

    private static void Mean(Utf8JsonWriter writer, ReadOnlySpan<byte> name, long sum, int count)
    {
        if (count == 0)
            writer.WriteNull(name);
        else
            writer.WriteNumber(name, (double)sum / count);
    }

    private static void WriteHash(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> name,
        ReadOnlySpan<byte> hash
    )
    {
        Span<byte> hex = stackalloc byte[hash.Length * 2];
        if (!Convert.TryToHexString(hash, hex, out _))
            ThrowHelper.ThrowIfInvalidOperation(null);
        writer.WriteString(name, hex);
    }

    private static byte[] LogicalDigest(RunPlan plan, GameIndex games)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(plan.SemanticId);
        Span<byte> key = stackalloc byte[13];
        if (games.Count == plan.PlannedGames)
        {
            // RunPlan keeps strategies in numeric order.
            for (int preset = 0; preset < plan.Presets.Length; preset++)
            for (int ordinal = 0; ordinal < plan.BoardsPerPreset; ordinal++)
                foreach (var strategy in plan.Strategies)
                    AppendGameDigest(hash, key, games[new(preset, ordinal, strategy)]);
        }
        else
            foreach (
                var game in games
                    .Values.OrderBy(g => g.Key.PresetIndex)
                    .ThenBy(g => g.Key.Ordinal)
                    .ThenBy(g => g.Key.Strategy)
            )
                AppendGameDigest(hash, key, game);
        return hash.GetHashAndReset();
    }

    internal sealed class GameIndex
    {
        private readonly RunPlan plan;
        private readonly GameResult[] values;
        private readonly GameResult?[]? dense;
        private readonly Dictionary<GameKey, GameResult>? sparse;

        public GameIndex(RunPlan plan, GameResult[] values)
        {
            this.plan = plan;
            this.values = values;
            if (values.Length == plan.PlannedGames)
                dense = new GameResult?[values.Length];
            else
                sparse = new(values.Length);
        }

        public int Count => values.Length;
        public IEnumerable<GameResult> Values => values;

        private int Offset(GameKey key) =>
            (key.PresetIndex * plan.BoardsPerPreset + key.Ordinal) * plan.Strategies.Length
            + plan.Strategies.IndexOf(key.Strategy);

        public bool TryAdd(GameResult game)
        {
            if (dense is null)
                return sparse!.TryAdd(game.Key, game);
            int index = Offset(game.Key);
            if (dense[index] is not null)
                return false;
            dense[index] = game;
            return true;
        }

        public bool TryGetValue(GameKey key, out GameResult game)
        {
            if (dense is null)
                return sparse!.TryGetValue(key, out game!);
            game = dense[Offset(key)]!;
            return game is not null;
        }

        public GameResult this[GameKey key] =>
            dense is not null ? dense[Offset(key)]! : sparse![key];
    }

    private static void AppendGameDigest(IncrementalHash hash, Span<byte> key, GameResult game)
    {
        BinaryPrimitives.WriteInt32LittleEndian(key, game.Key.PresetIndex);
        BinaryPrimitives.WriteInt32LittleEndian(key[4..], game.Key.Ordinal);
        BinaryPrimitives.WriteInt32LittleEndian(key[8..], (int)game.Key.Strategy);
        key[12] = game.Terminal ? (byte)1 : (byte)0;
        hash.AppendData(key);
        hash.AppendData(game.TraceHash);
    }

    private static ReadOnlySpan<byte> StatusName(RunStatus status) =>
        status switch
        {
            RunStatus.Succeeded => "Succeeded"u8,
            RunStatus.Failed => "Failed"u8,
            RunStatus.Incomplete => "Incomplete"u8,
            _ => throw new ArgumentOutOfRangeException(nameof(status)),
        };

    private static ReadOnlySpan<byte> ReasonName(RunStopReason reason) =>
        reason switch
        {
            RunStopReason.None => "None"u8,
            RunStopReason.Cancelled => "Cancelled"u8,
            RunStopReason.Deadline => "Deadline"u8,
            RunStopReason.ResourceLimit => "ResourceLimit"u8,
            RunStopReason.Interrupted => "Interrupted"u8,
            RunStopReason.NumericInvariant => "NumericInvariant"u8,
            RunStopReason.InvariantViolation => "InvariantViolation"u8,
            RunStopReason.Storage => "Storage"u8,
            RunStopReason.CorruptJournal => "CorruptJournal"u8,
            RunStopReason.DeviceFailure => "DeviceFailure"u8,
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
}
