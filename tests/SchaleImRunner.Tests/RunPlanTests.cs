using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Semantics;

namespace SchaleImRunner.Tests;

public class RunPlanTests
{
    private static Preset Tiny(ReadOnlySpan<byte> id) =>
        new(id, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));

    [Test]
    public async Task CliSelectionAndPlanReadbackShareTheApplicationRosters()
    {
        var presets = Presets.Select(Presets.DefaultIds);
        var strategies = StrategyDefinitions.Select(StrategyDefinitions.DefaultIds);
        var plan = new RunPlan(1, presets, strategies, 1);
        var restored = RunPlan.Parse(plan.ToUtf8());
        await Assert.That(presets == Presets.All && plan.Presets == presets).IsTrue();
        await Assert
            .That(strategies == StrategyDefinitions.Main && plan.Strategies == strategies)
            .IsTrue();
        await Assert
            .That(restored.Presets == presets && restored.Strategies == strategies)
            .IsTrue();
        for (int i = 0; i < presets.Length; i++)
            await Assert.That(ReferenceEquals(restored.Presets[i], presets[i])).IsTrue();

        var subset = Presets.Select("PS20,PS09");
        var selectedStrategies = StrategyDefinitions.Select("P01,C06");
        var subsetPlan = new RunPlan(1, subset, selectedStrategies, 1);
        var subsetRestored = RunPlan.Parse(subsetPlan.ToUtf8());
        await Assert.That(Presets.Select("PS09,PS20") == subset).IsTrue();
        await Assert.That(StrategyDefinitions.Select("C06,P01") == selectedStrategies).IsTrue();
        await Assert
            .That(subsetPlan.Presets == subset && subsetRestored.Presets == subset)
            .IsTrue();
        await Assert.That(subsetRestored.Strategies == selectedStrategies).IsTrue();

        ImmutableArray<Preset> supplied = [Tiny("a"u8), Tiny("b"u8)];
        var diagnosticPlan = new RunPlan(1, supplied, selectedStrategies, 1);
        await Assert.That(diagnosticPlan.Presets == supplied).IsTrue();
    }

    [Test]
    public async Task SelectingDefaultRostersDoesNotAllocateCollections()
    {
        _ = Presets.Select(Presets.DefaultIds);
        _ = StrategyDefinitions.Select(StrategyDefinitions.DefaultIds);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _ = Presets.Select(Presets.DefaultIds);
            _ = StrategyDefinitions.Select(StrategyDefinitions.DefaultIds);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task ModifiedRegisteredDefinitionsRemainDistinctAndInvalidSelectionsAreRejected()
    {
        var modified = Tiny(Presets.All[0].Id);
        var plan = new RunPlan(1, [modified], [StrategyId.P01], 1);
        var restored = RunPlan.Parse(plan.ToUtf8());
        await Assert.That(restored.Presets[0].ValueEquals(modified)).IsTrue();
        await Assert.That(ReferenceEquals(restored.Presets[0], Presets.All[0])).IsFalse();
        foreach (
            Action invalid in new Action[]
            {
                () => Presets.Select("PS09,PS09"),
                () => Presets.Select("unknown"),
                () => StrategyDefinitions.Select("P01,P01"),
                () => StrategyDefinitions.Select("unknown"),
            }
        )
            await Assert.That(invalid).Throws<ArgumentException>();
    }

    [Test]
    public async Task AllRegisteredStrategiesCanBePlanned()
    {
        var strategies = StrategyDefinitions.All;
        await Assert.That(strategies.SequenceEqual(Enum.GetValues<StrategyId>())).IsTrue();
        var plan = new RunPlan(1, [Tiny("tiny"u8)], strategies, 2);
        await Assert.That(plan.Strategies.SequenceEqual(strategies)).IsTrue();
        await Assert.That(plan.PlannedGames).IsEqualTo(strategies.Length * 2);
        await Assert
            .That(RunPlan.Parse(plan.ToUtf8()).Strategies.SequenceEqual(strategies))
            .IsTrue();
    }

    [Test]
    public async Task Utf8CanonicalPlanRoundTripsAndIdentityIncludesExperimentInputs()
    {
        var preset = Tiny("備品𐀀"u8);
        Guid id = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        var plan = new RunPlan(123, [preset], [StrategyId.P01], 2, id);
        string path = Path.Combine(Path.GetTempPath(), $"schaleim-plan-{Guid.NewGuid():N}.json");
        try
        {
            plan.Save(path);
            var actual = RunPlan.Read(path);
            await Assert.That(actual.Presets[0].Id.SequenceEqual(preset.Id)).IsTrue();
            await Assert.That(actual.ToUtf8().SequenceEqual(plan.ToUtf8())).IsTrue();
            await Assert.That(actual.Identity.SequenceEqual(plan.Identity)).IsTrue();
            await Assert.That(() => plan.Save(path)).Throws<IOException>();
        }
        finally
        {
            File.Delete(path);
        }
        foreach (
            var changed in new[]
            {
                new RunPlan(124, [preset], [StrategyId.P01], 2, id),
                new RunPlan(123, [preset], [StrategyId.P01], 3, id),
                new RunPlan(123, [preset], [StrategyId.P01], 2, Guid.NewGuid()),
            }
        )
        {
            await Assert.That(changed.SemanticId.SequenceEqual(plan.SemanticId)).IsTrue();
            await Assert.That(changed.Identity.SequenceEqual(plan.Identity)).IsFalse();
        }
        byte[] expectedInput =
        [
            .. "schaleim-run/v1\0events/v1\0report/v1\0"u8,
            .. SemanticId.ForRuntime([preset], [StrategyId.P01]),
            .. SemanticId.ForBoards([preset]),
        ];
        byte[] expected = Encoding.UTF8.GetBytes(
            Convert.ToHexString(SHA256.HashData(expectedInput))
        );
        await Assert.That(plan.SemanticId.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task CorruptedOrNoncanonicalEncodingIsRejectedButCanonicalSeedEditHasNewIdentity()
    {
        var preset = Tiny("tiny"u8);
        var plan = new RunPlan(123, [preset], [StrategyId.P01], 2);
        string json = Encoding.UTF8.GetString(plan.ToUtf8());
        string semantic = Encoding.UTF8.GetString(plan.SemanticId);
        string changedSemantic = (semantic[0] == '0' ? "1" : "0") + semantic[1..];
        foreach (
            string corrupt in new[]
            {
                json.Replace("schaleim-run-plan/v1", "unknown-plan-format"),
                json.Replace(semantic, changedSemantic),
                " " + json,
                json + " ",
                json.Replace("\"seed\":123", "\"seed\": 123"),
            }
        )
            await Assert
                .That(() => RunPlan.Parse(Encoding.UTF8.GetBytes(corrupt)))
                .Throws<InvalidDataException>();
        var seedEdited = RunPlan.Parse(
            Encoding.UTF8.GetBytes(json.Replace("\"seed\":123", "\"seed\":124"))
        );
        await Assert.That(seedEdited.Boards.RootSeed).IsEqualTo(124UL);
        await Assert.That(seedEdited.SemanticId.SequenceEqual(plan.SemanticId)).IsTrue();
        await Assert.That(seedEdited.Identity.SequenceEqual(plan.Identity)).IsFalse();
    }

    [Test]
    public async Task PlanAndResourceLimitsRejectInvalidInputs()
    {
        var preset = Tiny("tiny"u8);
        foreach (
            Action invalid in new Action[]
            {
                () => new RunPlan(1, [], [StrategyId.P01], 1),
                () => new RunPlan(1, [preset, preset], [StrategyId.P01], 1),
                () => new RunPlan(1, [preset, Tiny("tiny"u8)], [StrategyId.P01], 1),
                () => new RunPlan(1, [preset], [], 1),
                () => new RunPlan(1, [preset], [StrategyId.P01, StrategyId.P01], 1),
                () => new RunPlan(1, [preset], [StrategyId.P01], 1, Guid.Empty),
            }
        )
            await Assert.That(invalid).Throws<ArgumentException>();
        await Assert
            .That(() => new RunPlan(1, [preset], [(StrategyId)999], 1))
            .Throws<ArgumentOutOfRangeException>();
        await Assert
            .That(() => new RunPlan(1, [preset], [StrategyId.P01], 0))
            .Throws<ArgumentOutOfRangeException>();
        await Assert
            .That(() => new RunPlan(1, [preset], [StrategyId.P01, StrategyId.L06], int.MaxValue))
            .Throws<OverflowException>();
        foreach (
            var options in new RunOptions[]
            {
                new() { Workers = 0 },
                new() { Workers = 9 },
                new() { ActiveGames = 0 },
                new() { ActiveGames = 65 },
                new() { ContinuationRoots = 0 },
                new() { CacheBytes = -1 },
                new() { CheckpointEvents = 0 },
                new() { CheckpointEvents = 1025 },
                new() { TimeLimit = TimeSpan.Zero },
                new() { TimeLimit = TimeSpan.FromSeconds(4294968) },
                new() { TimeLimit = TimeSpan.FromTicks(-1) },
            }
        )
            await Assert.That(options.Validate).Throws<ArgumentOutOfRangeException>();
        new RunOptions().Validate();
        new RunOptions { TimeLimit = TimeSpan.FromSeconds(4294967) }.Validate();
        new RunOptions { TimeLimit = TimeSpan.FromTicks(1) }.Validate();
        new RunOptions
        {
            CacheBytes = 0,
            Workers = 1,
            ActiveGames = 1,
            CheckpointEvents = 1,
            TimeLimit = TimeSpan.FromSeconds(1),
        }.Validate();
    }

    [Test]
    public async Task PlanAllowsMoreThanOneMillionGamesWithoutMaterializingGames()
    {
        var plan = new RunPlan(1, [Tiny("large"u8)], [StrategyId.P01, StrategyId.L06], 500_001);
        await Assert.That(plan.PlannedGames).IsEqualTo(1_000_002);
    }
}
