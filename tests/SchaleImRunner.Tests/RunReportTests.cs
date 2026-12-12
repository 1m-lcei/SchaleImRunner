using System.Security.Cryptography;
using System.Text.Json;
using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class RunReportTests
{
    private static readonly Preset Tiny = new(
        "report-tiny"u8,
        new(1, 1, 1),
        new(1, 2, 1),
        new(1, 1, 0)
    );
    private static readonly byte[] Hash = SHA256.HashData("committed"u8);

    [Test]
    public async Task PartialPairsUseOneCommonPopulationAndEndgameMeansUseTheirOwnDenominators()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01, StrategyId.L08], 3);
        ReplayedGame[] games =
        [
            Game(0, StrategyId.P01, 1, true),
            Game(0, StrategyId.L08, 0, false),
            Game(1, StrategyId.L08, 3, true),
            Game(2, StrategyId.P01, 0, false),
        ];
        var snapshot = Snapshot(plan, games);
        using var json = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                snapshot,
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Interrupted
            )
        );
        var root = json.RootElement;
        await Assert.That(root.GetProperty("provisional").GetBoolean()).IsTrue();
        await Assert.That(root.GetProperty("completedGames").GetInt32()).IsEqualTo(4);
        var preset = root.GetProperty("presets")[0];
        await Assert
            .That(
                preset
                    .GetProperty("commonCompletedOrdinals")
                    .EnumerateArray()
                    .Select(x => x.GetInt32())
                    .SequenceEqual([0])
            )
            .IsTrue();
        var l08 = preset
            .GetProperty("strategies")
            .EnumerateArray()
            .Single(s => s.GetProperty("strategy").GetString() == "L08");
        await Assert.That(l08.GetProperty("callsSum").GetInt64()).IsEqualTo(9L);
        await Assert.That(l08.GetProperty("callsHistogram")[3].GetInt32()).IsEqualTo(1);
        await Assert.That(l08.GetProperty("callsHistogram")[6].GetInt32()).IsEqualTo(1);
        await Assert
            .That(l08.GetProperty("pairedP01").GetProperty("count").GetInt32())
            .IsEqualTo(1);
        await Assert
            .That(l08.GetProperty("pairedP01").GetProperty("meanCallDifference").GetDouble())
            .IsEqualTo(-1d);
        await Assert.That(l08.GetProperty("b2Count").GetInt32()).IsEqualTo(1);
        await Assert.That(l08.GetProperty("b2Frequency").GetDouble()).IsEqualTo(0.5d);
        await Assert.That(l08.GetProperty("conditionalMeanM2").GetDouble()).IsEqualTo(3d);
        await Assert.That(l08.GetProperty("conditionalMeanW2Star").GetDouble()).IsEqualTo(23d);
        await Assert.That(l08.GetProperty("d2Sum").GetInt64()).IsEqualTo(21L);
        await Assert.That(l08.GetProperty("meanD2").GetDouble()).IsEqualTo(10.5d);
        var m2Plus2 = l08.GetProperty("m2Plus2Distribution");
        await Assert.That(m2Plus2.GetProperty("n").GetInt32()).IsEqualTo(1);
        await Assert.That(m2Plus2.GetProperty("p95").GetInt32()).IsEqualTo(5);
        await Assert
            .That(
                m2Plus2
                    .GetProperty("histogram")
                    .EnumerateArray()
                    .Select(x => x.GetInt32())
                    .SequenceEqual([0, 0, 0, 0, 0, 1])
            )
            .IsTrue();
        await Assert
            .That(() => RunReport.Generate(plan, snapshot, Hash, Hash, RunStatus.Succeeded))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task EmptyAndNoB2CellsHaveDefinedNullsAndNoMissingGameZeros()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01], 1);
        using var empty = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                Snapshot(plan, []),
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Cancelled
            )
        );
        var cell = empty.RootElement.GetProperty("presets")[0].GetProperty("strategies")[0];
        await Assert.That(cell.GetProperty("completed").GetInt32()).IsEqualTo(0);
        await Assert.That(cell.GetProperty("meanCalls").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(cell.GetProperty("meanD2").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert
            .That(cell.GetProperty("conditionalMeanM2").ValueKind)
            .IsEqualTo(JsonValueKind.Null);
        using var completed = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                Snapshot(plan, [Game(0, StrategyId.P01, 0, false)]),
                Hash,
                Hash,
                RunStatus.Succeeded
            )
        );
        cell = completed.RootElement.GetProperty("presets")[0].GetProperty("strategies")[0];
        await Assert.That(cell.GetProperty("meanD2").GetDouble()).IsEqualTo(0d);
        await Assert
            .That(cell.GetProperty("conditionalMeanW2Star").ValueKind)
            .IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task SortedLogicalDigestAndQualityIgnoreGameArrivalAndPhysicalCommitHash()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01, StrategyId.L08], 1);
        ReplayedGame[] games =
        [
            Game(0, StrategyId.P01, 1, true),
            Game(0, StrategyId.L08, 0, false),
        ];
        byte[] first = RunReport.Generate(
            plan,
            Snapshot(plan, games, 2),
            Hash,
            Hash,
            RunStatus.Succeeded
        );
        byte[] reordered = RunReport.Generate(
            plan,
            Snapshot(plan, games.Reverse(), 2),
            Hash,
            Hash,
            RunStatus.Succeeded
        );
        await Assert.That(first.AsSpan().SequenceEqual(reordered)).IsTrue();
        byte[] otherCommit = SHA256.HashData("different physical chunking"u8);
        using var a = JsonDocument.Parse(first);
        using var b = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                Snapshot(plan, games, 2),
                Hash,
                otherCommit,
                RunStatus.Succeeded
            )
        );
        await Assert.That(a.RootElement.GetProperty("historicalFailures").GetInt64()).IsEqualTo(2L);
        await Assert
            .That(a.RootElement.GetProperty("logicalDigest").GetString())
            .IsEqualTo(b.RootElement.GetProperty("logicalDigest").GetString());
        await Assert
            .That(a.RootElement.GetProperty("presets").GetRawText())
            .IsEqualTo(b.RootElement.GetProperty("presets").GetRawText());
        await Assert
            .That(
                a.RootElement.GetProperty("journalCommitHash").GetString()
                    == b.RootElement.GetProperty("journalCommitHash").GetString()
            )
            .IsFalse();
        var otherPlan = new RunPlan(2, [Tiny], [StrategyId.P01, StrategyId.L08], 1);
        await Assert
            .That(() =>
                RunReport.Generate(
                    otherPlan,
                    Snapshot(plan, games),
                    Hash,
                    Hash,
                    RunStatus.Succeeded
                )
            )
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task PairwiseAndFractionalTail()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01, StrategyId.L08, StrategyId.G07], 21);
        var games = new List<ReplayedGame>();
        for (int i = 0; i < 21; i++)
        {
            games.Add(Game(i, StrategyId.P01, 0, false));
            games.Add(
                Game(
                    i,
                    StrategyId.L08,
                    i == 20 ? 10
                        : i == 19 ? 5
                        : 0,
                    false
                )
            );
        }
        using var report = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                Snapshot(plan, games),
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Interrupted
            )
        );
        var preset = report.RootElement.GetProperty("presets")[0];
        await Assert.That(preset.GetProperty("commonCompletedCount").GetInt32()).IsEqualTo(0);
        var cell = preset
            .GetProperty("strategies")
            .EnumerateArray()
            .Single(s => s.GetProperty("strategy").GetString() == "L08");
        await Assert
            .That(cell.GetProperty("pairedP01").GetProperty("count").GetInt32())
            .IsEqualTo(21);
        await Assert
            .That(
                Math.Abs(
                    cell.GetProperty("missesDistribution").GetProperty("cvar95").GetDouble()
                        - (10 + .05 * 5) / 1.05
                ) < 1e-10
            )
            .IsTrue();
        var misses = cell.GetProperty("missesDistribution");
        await Assert.That(misses.GetProperty("n").GetInt32()).IsEqualTo(21);
        await Assert.That(misses.GetProperty("mean").GetDouble()).IsEqualTo(15d / 21);
        await Assert.That(misses.GetProperty("p95").GetInt32()).IsEqualTo(5);
        await Assert.That(misses.GetProperty("p99").GetInt32()).IsEqualTo(10);
        await Assert.That(misses.GetProperty("max").GetInt32()).IsEqualTo(10);
        await Assert
            .That(
                misses
                    .GetProperty("histogram")
                    .EnumerateArray()
                    .Select(x => x.GetInt32())
                    .SequenceEqual([19, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])
            )
            .IsTrue();
    }

    [Test]
    public async Task InvalidAttemptAndSegmentEnumsRemainCorruptData()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01], 1);
        var data = new RunReportData(plan.Identity.ToArray(), [], [], [], 0);
        var undefined = (RunStopReason)byte.MaxValue;
        foreach (
            var corrupt in new[]
            {
                data with
                {
                    Attempts =
                    [
                        new(new(0, 0, StrategyId.P01), Guid.NewGuid(), false, undefined, 0, 0),
                    ],
                },
                data with
                {
                    Segments = [new(Guid.NewGuid(), false, 0, 0, 0, 0, undefined)],
                },
                data with
                {
                    Attempts = [null!],
                },
                data with
                {
                    Segments = [null!],
                },
            }
        )
            await Assert
                .That(() =>
                    RunReport.Generate(
                        plan,
                        corrupt,
                        Hash,
                        Hash,
                        RunStatus.Incomplete,
                        RunStopReason.Cancelled
                    )
                )
                .Throws<InvalidDataException>();
    }

    [Test]
    public async Task CompleteReportIndexRejectsDuplicateAndInvalidKeys()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01, StrategyId.L08], 1);
        var data = RunReportData.FromReplay(
            Snapshot(plan, [Game(0, StrategyId.P01, 0, false), Game(0, StrategyId.L08, 1, false)])
        );
        var duplicate = data with { Games = [data.Games[0], data.Games[0]] };
        await Assert
            .That(() => RunReport.Generate(plan, duplicate, Hash, Hash, RunStatus.Succeeded))
            .Throws<InvalidDataException>();
        var invalid = data with
        {
            Games = [data.Games[0], data.Games[1] with { Key = new(0, 1, StrategyId.L08) }],
        };
        await Assert
            .That(() => RunReport.Generate(plan, invalid, Hash, Hash, RunStatus.Succeeded))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task SparseLargePlanDigestIgnoresArrivalOrder()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01, StrategyId.L08], 1_000_000_000);
        ReplayedGame[] games =
        [
            Game(9_999, StrategyId.L08, 1, false),
            Game(0, StrategyId.P01, 0, false),
            Game(0, StrategyId.L08, 2, false),
        ];
        byte[] first = RunReport.Generate(
            plan,
            Snapshot(plan, games),
            Hash,
            Hash,
            RunStatus.Incomplete,
            RunStopReason.Interrupted
        );
        byte[] reordered = RunReport.Generate(
            plan,
            Snapshot(plan, games.Reverse()),
            Hash,
            Hash,
            RunStatus.Incomplete,
            RunStopReason.Interrupted
        );
        await Assert.That(first.AsSpan().SequenceEqual(reordered)).IsTrue();
    }

    [Test]
    public async Task PairConfidenceIntervalsNeedTwoObservations()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01, StrategyId.L08], 1);
        using var empty = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                Snapshot(plan, []),
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Interrupted
            )
        );
        var diff = empty
            .RootElement.GetProperty("presets")[0]
            .GetProperty("strategies")[1]
            .GetProperty("pairedP01")
            .GetProperty("calls");
        await Assert.That(diff.GetProperty("mean").ValueKind).IsEqualTo(JsonValueKind.Null);
        using var one = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                Snapshot(
                    plan,
                    [Game(0, StrategyId.P01, 0, false), Game(0, StrategyId.L08, 1, false)]
                ),
                Hash,
                Hash,
                RunStatus.Succeeded
            )
        );
        diff = one
            .RootElement.GetProperty("presets")[0]
            .GetProperty("strategies")[1]
            .GetProperty("pairedP01")
            .GetProperty("calls");
        await Assert.That(diff.GetProperty("mean").GetDouble()).IsEqualTo(1d);
        await Assert.That(diff.GetProperty("sampleSd").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(diff.GetProperty("ci95Lower").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task MeanCostConfidenceIntervalUsesCompletedGamesAndSampleVariance()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01], 3);
        JsonElement Distribution(params int[] misses)
        {
            using var report = JsonDocument.Parse(
                RunReport.Generate(
                    plan,
                    Snapshot(plan, misses.Select((m, i) => Game(i, StrategyId.P01, m, false))),
                    Hash,
                    Hash,
                    RunStatus.Incomplete,
                    RunStopReason.Interrupted
                )
            );
            return report
                .RootElement.GetProperty("presets")[0]
                .GetProperty("strategies")[0]
                .GetProperty("callsDistribution")
                .Clone();
        }

        var empty = Distribution();
        await Assert.That(empty.GetProperty("mean").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(empty.GetProperty("sampleSd").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(empty.GetProperty("ci95Lower").ValueKind).IsEqualTo(JsonValueKind.Null);
        var one = Distribution(1);
        await Assert.That(one.GetProperty("mean").GetDouble()).IsEqualTo(4d);
        await Assert.That(one.GetProperty("ci95Upper").ValueKind).IsEqualTo(JsonValueKind.Null);
        var constant = Distribution(1, 1);
        await Assert.That(constant.GetProperty("ci95Lower").GetDouble()).IsEqualTo(4d);
        await Assert.That(constant.GetProperty("ci95Upper").GetDouble()).IsEqualTo(4d);
        var varied = Distribution(1, 3);
        await Assert.That(varied.GetProperty("n").GetInt32()).IsEqualTo(2);
        await Assert.That(varied.GetProperty("mean").GetDouble()).IsEqualTo(5d);
        await Assert
            .That(Math.Abs(varied.GetProperty("sampleSd").GetDouble() - Math.Sqrt(2)) < 1e-12)
            .IsTrue();
        await Assert
            .That(
                Math.Abs(varied.GetProperty("ci95Lower").GetDouble() - (5 - 1.95996398454)) < 1e-12
            )
            .IsTrue();
        await Assert
            .That(
                Math.Abs(varied.GetProperty("ci95Upper").GetDouble() - (5 + 1.95996398454)) < 1e-12
            )
            .IsTrue();
        await Assert
            .That(varied.GetProperty("confidenceIntervalMethod").GetString())
            .IsEqualTo("normal approximation");
        var data = RunReportData.FromReplay(
            Snapshot(
                plan,
                [
                    Game(0, StrategyId.P01, 1, false),
                    Game(1, StrategyId.P01, 3, false),
                    Game(2, StrategyId.P01, 8, false),
                ]
            )
        );
        data = data with
        {
            Games = [data.Games[0], data.Games[1], data.Games[2] with { Terminal = false }],
        };
        using var partial = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                data,
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Interrupted
            )
        );
        var partialCalls = partial
            .RootElement.GetProperty("presets")[0]
            .GetProperty("strategies")[0]
            .GetProperty("callsDistribution");
        await Assert.That(partialCalls.GetProperty("n").GetInt32()).IsEqualTo(2);
        await Assert.That(partialCalls.GetProperty("mean").GetDouble()).IsEqualTo(5d);
    }

    [Test]
    public async Task PairConfidenceIntervalUsesSampleVarianceOfPairedDifferences()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01, StrategyId.L08], 2);
        using var report = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                Snapshot(
                    plan,
                    [
                        Game(0, StrategyId.P01, 0, false),
                        Game(0, StrategyId.L08, 1, false),
                        Game(1, StrategyId.P01, 5, false),
                        Game(1, StrategyId.L08, 8, false),
                    ]
                ),
                Hash,
                Hash,
                RunStatus.Succeeded
            )
        );
        var diff = report
            .RootElement.GetProperty("presets")[0]
            .GetProperty("strategies")[1]
            .GetProperty("pairedP01")
            .GetProperty("calls");
        await Assert.That(diff.GetProperty("n").GetInt32()).IsEqualTo(2);
        await Assert.That(diff.GetProperty("mean").GetDouble()).IsEqualTo(2d);
        await Assert
            .That(Math.Abs(diff.GetProperty("sampleSd").GetDouble() - Math.Sqrt(2)) < 1e-12)
            .IsTrue();
        await Assert
            .That(Math.Abs(diff.GetProperty("ci95Lower").GetDouble() - (2 - 1.95996398454)) < 1e-12)
            .IsTrue();
        await Assert
            .That(Math.Abs(diff.GetProperty("ci95Upper").GetDouble() - (2 + 1.95996398454)) < 1e-12)
            .IsTrue();
    }

    [Test]
    public async Task PairingDoesNotCrossPresets()
    {
        var second = new Preset("report-second"u8, new(1, 1, 1), new(1, 2, 1), new(1, 1, 0));
        var plan = new RunPlan(1, [Tiny, second], [StrategyId.P01, StrategyId.L08], 1);
        var first = Game(0, StrategyId.P01, 0, false);
        var other = Game(0, StrategyId.L08, 1, false);
        var data = RunReportData.FromReplay(Snapshot(plan, [first, other]));
        data = data with
        {
            Games = [data.Games[0], data.Games[1] with { Key = new(1, 0, StrategyId.L08) }],
        };
        using var report = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                data,
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Interrupted
            )
        );
        foreach (var preset in report.RootElement.GetProperty("presets").EnumerateArray())
        foreach (
            var cell in preset
                .GetProperty("strategies")
                .EnumerateArray()
                .Where(c => c.GetProperty("strategy").GetString() == "L08")
        )
            await Assert
                .That(cell.GetProperty("pairedP01").GetProperty("count").GetInt32())
                .IsEqualTo(0);
    }

    [Test]
    public async Task AttemptsSeparateBoardsRetriesAndElapsedTime()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01], 3);
        var completed = Game(0, StrategyId.P01, 0, false);
        var data = RunReportData.FromReplay(Snapshot(plan, [completed]));
        var first = new GameKey(0, 0, StrategyId.P01);
        var second = new GameKey(0, 1, StrategyId.P01);
        data = data with
        {
            Attempts =
            [
                new(first, Guid.NewGuid(), false, RunStopReason.DeviceFailure, 1, 2),
                new(first, Guid.NewGuid(), true, RunStopReason.None, 3, 4),
                new(second, Guid.NewGuid(), false, RunStopReason.Interrupted, null, 5),
            ],
        };
        using var report = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                data,
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Interrupted
            )
        );
        var global = report.RootElement.GetProperty("attempts");
        var cell = report
            .RootElement.GetProperty("presets")[0]
            .GetProperty("strategies")[0]
            .GetProperty("attempts");
        foreach (var a in new[] { global, cell })
        {
            await Assert.That(a.GetProperty("completedBoards").GetInt32()).IsEqualTo(1);
            await Assert.That(a.GetProperty("failedBoards").GetInt32()).IsEqualTo(0);
            await Assert.That(a.GetProperty("interruptedBoards").GetInt32()).IsEqualTo(1);
            await Assert.That(a.GetProperty("unrun").GetInt32()).IsEqualTo(1);
            await Assert.That(a.GetProperty("failed").GetInt32()).IsEqualTo(1);
            await Assert.That(a.GetProperty("retries").GetInt32()).IsEqualTo(1);
            await Assert
                .That(
                    a.GetProperty("allPreparationSeconds").GetProperty("knownSeconds").GetDouble()
                )
                .IsEqualTo(4d);
            await Assert
                .That(a.GetProperty("allPreparationSeconds").GetProperty("unknown").GetInt32())
                .IsEqualTo(1);
        }
        var invalid = data with
        {
            Attempts = [new(first, Guid.NewGuid(), true, RunStopReason.None, double.NaN, 0)],
        };
        await Assert
            .That(() =>
                RunReport.Generate(
                    plan,
                    invalid,
                    Hash,
                    Hash,
                    RunStatus.Incomplete,
                    RunStopReason.Interrupted
                )
            )
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task BoardAttemptCountsUseLatestReasonAndIncludePartialGamesWithoutTiming()
    {
        var plan = new RunPlan(1, [Tiny], [StrategyId.P01], 5);
        var data = RunReportData.FromReplay(Snapshot(plan, [Game(0, StrategyId.P01, 0, false)]));
        GameKey Key(int ordinal) => new(0, ordinal, StrategyId.P01);
        data = data with
        {
            Games = [data.Games[0], data.Games[0] with { Key = Key(3), Terminal = false }],
            Attempts =
            [
                new(Key(0), Guid.NewGuid(), false, RunStopReason.Storage, 1, 2),
                new(Key(0), Guid.NewGuid(), true, RunStopReason.None, 3, 4),
                new(Key(1), Guid.NewGuid(), false, RunStopReason.Storage, null, 5),
                new(Key(1), Guid.NewGuid(), false, RunStopReason.Interrupted, 6, null),
                new(Key(2), Guid.NewGuid(), false, RunStopReason.Interrupted, 7, 8),
                new(Key(2), Guid.NewGuid(), false, RunStopReason.DeviceFailure, 9, 10),
            ],
        };
        using var report = JsonDocument.Parse(
            RunReport.Generate(
                plan,
                data,
                Hash,
                Hash,
                RunStatus.Incomplete,
                RunStopReason.Interrupted
            )
        );
        var global = report.RootElement.GetProperty("attempts");
        var cell = report
            .RootElement.GetProperty("presets")[0]
            .GetProperty("strategies")[0]
            .GetProperty("attempts");
        await Assert.That(global.GetRawText()).IsEqualTo(cell.GetRawText());
        await Assert.That(global.GetProperty("completed").GetInt32()).IsEqualTo(1);
        await Assert.That(global.GetProperty("failed").GetInt32()).IsEqualTo(3);
        await Assert.That(global.GetProperty("interrupted").GetInt32()).IsEqualTo(2);
        await Assert.That(global.GetProperty("completedBoards").GetInt32()).IsEqualTo(1);
        await Assert.That(global.GetProperty("failedBoards").GetInt32()).IsEqualTo(1);
        await Assert.That(global.GetProperty("interruptedBoards").GetInt32()).IsEqualTo(2);
        await Assert.That(global.GetProperty("unrun").GetInt32()).IsEqualTo(1);
        await Assert.That(global.GetProperty("retries").GetInt32()).IsEqualTo(3);
        await Assert.That(global.GetProperty("unknownElapsed").GetInt32()).IsEqualTo(2);
        await Assert
            .That(global.GetProperty("allPreparationSeconds").GetProperty("n").GetInt32())
            .IsEqualTo(5);
        await Assert
            .That(
                global.GetProperty("allPreparationSeconds").GetProperty("knownSeconds").GetDouble()
            )
            .IsEqualTo(26d);
        await Assert
            .That(global.GetProperty("allPlaySeconds").GetProperty("p95").GetDouble())
            .IsEqualTo(10d);
        await Assert
            .That(global.GetProperty("failureCategories").GetProperty("Storage").GetInt32())
            .IsEqualTo(2);
    }

    private static ReplaySnapshot Snapshot(
        RunPlan plan,
        IEnumerable<ReplayedGame> games,
        int failures = 0
    ) =>
        new(
            games.ToDictionary(g => g.Key),
            0,
            failures,
            0,
            RunStopReason.None,
            plan.Identity.ToArray()
        );

    private static ReplayedGame Game(int ordinal, StrategyId strategy, int misses, bool b2)
    {
        var controller = new GameController(Tiny, [new(0, 1), new(1, 6)]);
        if (b2)
            controller.Open(0);
        for (int i = 0; i < misses; i++)
            controller.Open(3 + i);
        controller.Open(1);
        controller.Open(2);
        if (!b2)
            controller.Open(0);
        return new(
            new(0, ordinal, strategy),
            controller,
            PolicyMemory.Create(strategy, controller.State.Generation)
        )
        {
            Terminal = true,
            B2Reached = b2,
            M2 = b2 ? misses : null,
            W2Star = b2 ? 23 : null,
            Trace = SHA256.HashData([
                (byte)ordinal,
                (byte)strategy,
                (byte)misses,
                b2 ? (byte)1 : (byte)0,
            ]),
        };
    }
}
