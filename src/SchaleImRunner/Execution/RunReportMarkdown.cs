using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SchaleImRunner.Execution;

public static class RunReportMarkdown
{
    public static byte[] Generate(ReadOnlyMemory<byte> json) => Generate(json, "report.json");

    internal static byte[] Generate(
        ReadOnlyMemory<byte> json,
        string jsonFileName,
        bool legacyTiming = false
    )
    {
        using var document = JsonDocument.Parse(json);
        JsonElement report = document.RootElement;
        var text = new StringBuilder();
        text.AppendLine("# SchaleImRunner report").AppendLine();
        text.Append("Status: **")
            .Append(Value(report, "status"))
            .Append("** (reason: ")
            .Append(Value(report, "reason"))
            .Append("); games: ")
            .Append(Value(report, "completedGames"))
            .Append('/')
            .Append(Value(report, "plannedGames"))
            .Append("; historical failures: ")
            .Append(Value(report, "historicalFailures"))
            .AppendLine(".")
            .AppendLine();
        if (report.GetProperty("provisional").GetBoolean())
            text.AppendLine(
                    "Partial results use completed games only; missing and failed games contribute no outcome value."
                )
                .AppendLine();

        foreach (JsonElement preset in report.GetProperty("presets").EnumerateArray())
        {
            text.Append("## ")
                .Append(Value(preset, "preset"))
                .Append(" (planned ordinals: ")
                .Append(Value(preset, "plannedOrdinals"))
                .AppendLine(")")
                .AppendLine();
            text.AppendLine("Mean C 95% intervals use a normal approximation on completed games.")
                .AppendLine();
            text.AppendLine(
                    "| Strategy | Completed / planned | Mean C | Mean C 95% CI | p95 | p99 | CVaR upper 5% | Max C | D2 |"
                )
                .AppendLine("| --- | ---: | ---: | --- | ---: | ---: | ---: | ---: | ---: |");
            foreach (JsonElement strategy in preset.GetProperty("strategies").EnumerateArray())
            {
                JsonElement calls = strategy.GetProperty("callsDistribution");
                text.Append("| ")
                    .Append(Value(strategy, "strategy"))
                    .Append(" | ")
                    .Append(Value(strategy, "completed"))
                    .Append('/')
                    .Append(Value(strategy, "planned"))
                    .Append(" | ")
                    .Append(Value(calls, "mean"))
                    .Append(" | ")
                    .Append(Interval(calls))
                    .Append(" | ")
                    .Append(Value(calls, "p95"))
                    .Append(" | ")
                    .Append(Value(calls, "p99"))
                    .Append(" | ")
                    .Append(Value(calls, "cvar95"))
                    .Append(" | ")
                    .Append(Value(calls, "max"))
                    .Append(" | ")
                    .Append(Value(strategy, "meanD2"))
                    .AppendLine(" |");
            }
            text.AppendLine();
            text.AppendLine(
                    "Paired ΔC versus P01 uses ordinals completed by both strategies (negative favors the listed strategy)."
                )
                .AppendLine()
                .AppendLine("| Strategy | Pairs | Mean ΔC | SD | 95% CI |")
                .AppendLine("| --- | ---: | ---: | ---: | --- |");
            foreach (JsonElement strategy in preset.GetProperty("strategies").EnumerateArray())
            {
                JsonElement paired = strategy.GetProperty("pairedP01");
                JsonElement calls = paired.GetProperty("calls");
                text.Append("| ")
                    .Append(Value(strategy, "strategy"))
                    .Append(" | ")
                    .Append(Value(paired, "count"))
                    .Append(" | ")
                    .Append(Value(calls, "mean"))
                    .Append(" | ")
                    .Append(Value(calls, "sampleSd"))
                    .Append(" | ")
                    .Append(Interval(calls))
                    .AppendLine(" |");
            }
            text.AppendLine();
        }

        JsonElement attempts = report.GetProperty("attempts");
        text.AppendLine("## Attempts and time").AppendLine();
        text.Append("Completed attempts: ")
            .Append(Value(attempts, "completed"))
            .Append("; failed: ")
            .Append(Value(attempts, "failed"))
            .Append("; interrupted: ")
            .Append(Value(attempts, "interrupted"))
            .Append("; unrun games: ")
            .Append(Value(attempts, "unrun"))
            .Append("; retries: ")
            .Append(Value(attempts, "retries"))
            .Append("; unknown elapsed: ")
            .Append(Value(attempts, "unknownElapsed"))
            .AppendLine(".")
            .AppendLine();
        JsonElement failures = attempts.GetProperty("failureCategories");
        if (failures.EnumerateObject().Any())
        {
            text.Append("Failure categories: ");
            text.AppendJoin(
                ", ",
                failures.EnumerateObject().Select(p => p.Name + " " + Format(p.Value))
            );
            text.AppendLine(".").AppendLine();
        }
        JsonElement timing = report.GetProperty("timingTotals");
        int unknownSegments = timing.TryGetProperty("unknownAttemptSegments", out var missing)
            ? missing.GetInt32()
            : 0;
        if (!legacyTiming && unknownSegments > 0)
        {
            text.Append("Timing unavailable for ")
                .Append(unknownSegments)
                .AppendLine(" segment(s). Totals include measured segments only.")
                .AppendLine();
        }
        if (legacyTiming || unknownSegments == 0 || timing.GetProperty("segments").GetInt32() > 0)
            text.Append("Segments: ")
                .Append(Value(timing, "segments"))
                .Append("; preparation: ")
                .Append(Value(timing, "preparationSeconds"))
                .Append(" s; initial replay: ")
                .Append(Value(timing, "initialReplaySeconds"))
                .Append(" s; play: ")
                .Append(Value(timing, "playSeconds"))
                .Append(" s; cleanup: ")
                .Append(Value(timing, "cleanupSeconds"))
                .AppendLine(" s.")
                .AppendLine();
        JsonElement play = attempts.GetProperty("playSeconds");
        text.Append("Completed attempt play time: mean ")
            .Append(Value(play, "mean"))
            .Append(" s; p95 ")
            .Append(Value(play, "p95"))
            .Append(" s; max ")
            .Append(Value(play, "max"))
            .Append(" s; unknown ")
            .Append(Value(play, "unknown"))
            .AppendLine(".")
            .AppendLine();
        text.Append("The full distributions, tails, B2 details, and paired differences are in `")
            .Append(jsonFileName)
            .AppendLine("`.");
        return Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").ToString());
    }

    private static string Value(JsonElement element, string name) =>
        Format(element.GetProperty(name));

    private static string Interval(JsonElement element) =>
        element.GetProperty("ci95Lower").ValueKind == JsonValueKind.Null
            ? "—"
            : Value(element, "ci95Lower") + "…" + Value(element, "ci95Upper");

    private static string Format(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Null => "—",
            JsonValueKind.String => element
                .GetString()!
                .Replace("|", "\\|", StringComparison.Ordinal),
            JsonValueKind.Number => element
                .GetDouble()
                .ToString("0.###", CultureInfo.InvariantCulture),
            _ => throw new InvalidDataException("Unexpected report value."),
        };
}
