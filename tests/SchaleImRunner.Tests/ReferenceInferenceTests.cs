using System.Numerics;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class ReferenceInferenceTests
{
    [Test]
    public async Task CountsBeyondUInt64MatchIndependentMultinomial()
    {
        var preset = new Preset("wide"u8, new(1, 1, 15), new(1, 1, 15), new(1, 1, 15));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = new ReferenceInference(preset).Analyze(new(preset), cancellation.Token);
        BigInteger factorial = 1,
            denominator = 1;
        for (int i = 1; i <= 45; i++)
            factorial *= i;
        for (int i = 1; i <= 15; i++)
            denominator *= i;
        UInt128 expected = UInt128.CreateChecked(factorial / BigInteger.Pow(denominator, 3));
        await Assert.That(expected > ulong.MaxValue).IsTrue();
        await Assert.That(result.Total).IsEqualTo(expected);
        await Assert.That(result.Hits.ToArray().All(hit => hit == expected)).IsTrue();
        foreach (var candidate in result.Candidates.ToArray())
            await Assert.That(candidate.Mass).IsEqualTo(expected / 3);
    }

    [Test]
    public async Task TypedCountsMarginalsAndObservationChildrenMatchIndependentWorlds()
    {
        var preset = new Preset("tiny"u8, new(1, 2, 1), new(1, 1, 1), new(1, 1, 0));
        var region = Mask(0, 0, 2, 3);
        var worlds = Enumerate(preset, region);
        var inference = new ReferenceInference(preset);
        var initial = new PublicState(preset, Cells.All & ~region);
        var states = new List<PublicState> { initial };
        foreach (var cell in Cells.Indices(region))
        {
            states.Add(initial.Observe(cell, null));
            foreach (
                var placement in worlds
                    .SelectMany(w => w)
                    .Distinct()
                    .Where(p => (p.Mask & (1UL << cell)) != 0)
            )
                states.Add(initial.Observe(cell, placement));
        }
        foreach (var state in states)
        {
            var discovered = state.Discovered.ToArray();
            var consistent = worlds
                .Where(w => w.All(p => (p.Mask & state.Empty) == 0) && discovered.All(w.Contains))
                .ToArray();
            if (consistent.Length == 0)
                continue;
            var result = inference.AnalyzeChildren(state);
            await Assert.That(result.Parent.Total).IsEqualTo((UInt128)consistent.Length);
            await Assert
                .That(result.Parent.Candidates.Length)
                .IsEqualTo(consistent.SelectMany(w => w.Except(discovered)).Distinct().Count());
            for (var cell = 0; cell < Cells.Count; cell++)
            {
                var expected = consistent.Count(w =>
                    w.Except(discovered).Any(p => (p.Mask & (1UL << cell)) != 0)
                );
                await Assert.That(result.Parent.Hits[cell]).IsEqualTo((UInt128)expected);
            }
            foreach (var candidate in result.Parent.Candidates.ToArray())
            {
                var childWorlds = consistent.Where(w => w.Contains(candidate.Placement)).ToArray();
                await Assert.That(candidate.Mass).IsEqualTo((UInt128)childWorlds.Length);
                var best = Enumerable
                    .Range(0, Cells.Count)
                    .Max(cell =>
                        childWorlds.Count(w =>
                            w.Except(discovered)
                                .Where(p => p != candidate.Placement)
                                .Any(p => (p.Mask & (1UL << cell)) != 0)
                        )
                    );
                await Assert.That(result.HitBest[candidate.Placement]).IsEqualTo((UInt128)best);
            }
            foreach (var (missCell, best) in result.MissBest)
            {
                var childWorlds = consistent
                    .Where(w => w.All(p => (p.Mask & (1UL << missCell)) == 0))
                    .ToArray();
                var expected = Enumerable
                    .Range(0, Cells.Count)
                    .Max(cell =>
                        childWorlds.Count(w =>
                            w.Except(discovered).Any(p => (p.Mask & (1UL << cell)) != 0)
                        )
                    );
                await Assert.That(best).IsEqualTo((UInt128)expected);
            }
        }
    }

    [Test]
    public async Task LastItemDominanceUsesProperContainment()
    {
        var preset = new Preset("line"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Mask(0, 0, 1, 3));
        var result = new ReferenceInference(preset).AnalyzeChildren(state);
        await Assert.That(result.Parent.W).IsEqualTo(7UL);
        await Assert.That(result.Parent.G).IsEqualTo(2UL);
        await Assert.That(result.MissBest.Count).IsEqualTo(0);
        await Assert.That(result.HitBest.Values.All(value => value == 0)).IsTrue();
        var square = new PublicState(preset, Cells.All & ~Mask(0, 0, 1, 2));
        await Assert.That(new ReferenceInference(preset).Analyze(square).G).IsEqualTo(3UL);
    }

    [Test]
    public async Task SameKindLabelsAreNotCountedButTypedPartitionsAre()
    {
        var same = new Preset("same"u8, new(1, 1, 2), new(1, 1, 0), new(1, 1, 0));
        var typed = new Preset("typed"u8, new(1, 1, 1), new(1, 1, 1), new(1, 1, 0));
        var region = Mask(0, 0, 1, 2);
        await Assert
            .That(new ReferenceInference(same).Analyze(new(same, Cells.All & ~region)).Total)
            .IsEqualTo((UInt128)1);
        await Assert
            .That(new ReferenceInference(typed).Analyze(new(typed, Cells.All & ~region)).Total)
            .IsEqualTo((UInt128)2);
        var dominoes = new Preset("partitions"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        var typedDominoes = new Preset(
            "typed-partitions"u8,
            new(1, 2, 1),
            new(1, 2, 1),
            new(1, 1, 0)
        );
        var square = Mask(0, 0, 2, 2);
        await Assert
            .That(
                new ReferenceInference(dominoes).Analyze(new(dominoes, Cells.All & ~square)).Total
            )
            .IsEqualTo((UInt128)2);
        await Assert
            .That(
                new ReferenceInference(typedDominoes)
                    .Analyze(new(typedDominoes, Cells.All & ~square))
                    .Total
            )
            .IsEqualTo((UInt128)4);
    }

    [Test]
    public async Task CancellationAndStateLimitNeverReturnPartialValues()
    {
        var preset = new Preset("limit"u8, new(1, 2, 1), new(1, 1, 1), new(1, 1, 0));
        var state = new PublicState(preset);
        await Assert
            .That(() => new ReferenceInference(preset, 1).Analyze(state))
            .Throws<InferenceLimitException>();
        await Assert
            .That(() => new ReferenceInference(preset).Analyze(state, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
    }

    private static ulong Mask(int row, int column, int height, int width)
    {
        ulong mask = 0;
        for (var r = row; r < row + height; r++)
        for (var c = column; c < column + width; c++)
            mask |= 1UL << (r * 9 + c);
        return mask;
    }

    private static List<Placement[]> Enumerate(Preset preset, ulong region)
    {
        var candidates = preset
            .Kinds.ToArray()
            .Select(
                (kind, index) =>
                {
                    var masks = new HashSet<ulong>();
                    foreach (
                        var (height, width) in new[]
                        {
                            (kind.Height, kind.Width),
                            (kind.Width, kind.Height),
                        }
                    )
                        for (var row = 0; row + height <= 5; row++)
                        for (var col = 0; col + width <= 9; col++)
                        {
                            var mask = Mask(row, col, height, width);
                            if ((mask & region) == mask)
                                masks.Add(mask);
                        }
                    return masks.Select(mask => new Placement(index, mask)).ToArray();
                }
            )
            .ToArray();
        var worlds = new List<Placement[]>();
        var selected = new List<Placement>();
        Visit(0, 0, 0, 0);
        return worlds;

        void Visit(int kind, int count, int start, ulong occupied)
        {
            if (kind == preset.Kinds.Length)
            {
                worlds.Add(selected.ToArray());
                return;
            }
            if (count == preset.Kinds[kind].Count)
            {
                Visit(kind + 1, 0, 0, occupied);
                return;
            }
            for (var i = start; i < candidates[kind].Length; i++)
            {
                var placement = candidates[kind][i];
                if ((occupied & placement.Mask) != 0)
                    continue;
                selected.Add(placement);
                Visit(kind, count + 1, i + 1, occupied | placement.Mask);
                selected.RemoveAt(selected.Count - 1);
            }
        }
    }
}
