using System.Globalization;
using System.Text;
using SchaleImRunner.Execution;

namespace SchaleImRunner.Tests;

public class RunReportMarkdownTests
{
    [Test]
    public async Task ProvisionalReportUsesInvariantNumbersAndShowsUndefinedStatistics()
    {
        const string json = """
            {
              "status": "Incomplete", "reason": "ResourceLimit", "provisional": true,
              "completedGames": 1, "plannedGames": 2, "historicalFailures": 1,
              "presets": [{
                "preset": "PS10", "plannedOrdinals": 2,
                "strategies": [{
                  "strategy": "P01", "planned": 2, "completed": 1, "meanD2": 1.5,
                  "callsDistribution": {"mean": 3.5, "ci95Lower": 3.125, "ci95Upper": 3.875, "p95": 4, "p99": 4, "cvar95": 4, "max": 4},
                  "pairedP01": {"count": 1, "calls": {"mean": 0, "sampleSd": null, "ci95Lower": null, "ci95Upper": null}}
                }]
              }],
              "attempts": {
                "completed": 1, "failed": 1, "interrupted": 0, "unrun": 0,
                "retries": 1, "unknownElapsed": 1,
                "failureCategories": {"ResourceLimit": 1},
                "playSeconds": {"mean": 0.125, "p95": 0.125, "max": 0.125, "unknown": 0}
              },
              "timingTotals": {
                "segments": 2, "preparationSeconds": 1.25, "initialReplaySeconds": 0.5,
                "playSeconds": 2.75, "cleanupSeconds": 0.25
              }
            }
            """;
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            string markdown = Encoding.UTF8.GetString(
                RunReportMarkdown.Generate(
                    Encoding.UTF8.GetBytes(json),
                    "report.provisional-test.json"
                )
            );
            await Assert.That(markdown).StartsWith("# SchaleImRunner report\n\n");
            await Assert.That(markdown.Contains('\r')).IsFalse();
            await Assert.That(markdown).Contains("Status: **Incomplete** (reason: ResourceLimit)");
            await Assert.That(markdown).Contains("Partial results use completed games only");
            await Assert
                .That(markdown)
                .Contains("Mean C 95% intervals use a normal approximation on completed games.");
            await Assert
                .That(markdown)
                .Contains("| P01 | 1/2 | 3.5 | 3.125…3.875 | 4 | 4 | 4 | 4 | 1.5 |");
            await Assert.That(markdown).Contains("| P01 | 1 | 0 | — | — |");
            await Assert.That(markdown).Contains("Failure categories: ResourceLimit 1.");
            await Assert.That(markdown).Contains("preparation: 1.25 s");
            await Assert.That(markdown).Contains("mean 0.125 s");
            await Assert.That(markdown).EndsWith("in `report.provisional-test.json`.\n");
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
