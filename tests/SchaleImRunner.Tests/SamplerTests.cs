using System.Buffers.Binary;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class SamplerTests
{
    [Test]
    public async Task ByteBudgetPreflightsConstructionAndIncludesFreezeCopies()
    {
        var preset = new Preset("byte-budget"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        ulong available = Cells.Rectangle(0, 0, 2, 3);
        await Assert
            .That(() => new CompiledSampler(preset, available, maxBytes: (64L << 20) - 1))
            .Throws<SamplerLimitException>();
        await Assert
            .That(() => new CompiledSampler(preset, available, maxBytes: 64L << 20))
            .Throws<SamplerLimitException>();
        var baseline = new CompiledSampler(preset, available);
        await Assert.That(baseline.RetainedBytes >= baseline.GraphPayloadBytes).IsTrue();
        await Assert.That(baseline.PeakEstimatedBytes > baseline.EstimatedBytes).IsTrue();
        var exactBudget = new CompiledSampler(
            preset,
            available,
            maxBytes: baseline.PeakEstimatedBytes
        );
        await Assert.That(exactBudget.Total).IsEqualTo(baseline.Total);
        await Assert.That(exactBudget.PeakEstimatedBytes).IsEqualTo(baseline.PeakEstimatedBytes);
        await Assert
            .That(() =>
                new CompiledSampler(preset, available, maxBytes: baseline.PeakEstimatedBytes - 1)
            )
            .Throws<SamplerLimitException>();
    }

    [Test]
    public async Task WideSuffixMatchesIndependentMultinomialAndBoundaryRanks()
    {
        var preset = new Preset("wide"u8, new(1, 1, 15), new(1, 1, 15), new(1, 1, 15));
        var sampler = new CompiledSampler(preset);
        System.Numerics.BigInteger Factorial(int n)
        {
            System.Numerics.BigInteger result = 1;
            for (int i = 2; i <= n; i++)
                result *= i;
            return result;
        }
        var expected = Factorial(45) / System.Numerics.BigInteger.Pow(Factorial(15), 3);
        await Assert.That(expected > ulong.MaxValue).IsTrue();
        await Assert.That(sampler.Total).IsEqualTo(checked((UInt128)expected));
        await Assert.That(sampler.Graph.UsesUInt64).IsFalse();
        UInt128 boundary = (UInt128)1 << 64;
        foreach (
            UInt128 rank in new UInt128[]
            {
                0,
                boundary - 1,
                boundary,
                boundary + 1,
                sampler.Total - 1,
            }
        )
            await Assert.That(sampler.Rank(sampler.Unrank(rank))).IsEqualTo(rank);
        await Assert
            .That(() => sampler.Unrank(sampler.Total))
            .Throws<ArgumentOutOfRangeException>();

        var draws = new Queue<UInt128>([sampler.Total, (sampler.Total - 1) | ((UInt128)1 << 127)]);
        var sampled = sampler.Sample(bytes =>
            BinaryPrimitives.WriteUInt128LittleEndian(bytes, draws.Dequeue())
        );
        await Assert.That(draws.Count).IsEqualTo(0);
        await Assert.That(sampler.Rank(sampled)).IsEqualTo(sampler.Total - 1);
    }

    [Test]
    public async Task SkipFirstOrderUsesColumnScanAndNarrowSuffix()
    {
        var preset = new Preset("order"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));
        var sampler = new CompiledSampler(preset, Cells.Bit(0) | Cells.Bit(1) | Cells.Bit(9));
        await Assert.That(sampler.Total).IsEqualTo((UInt128)3);
        await Assert.That(sampler.Unrank(0)[0].Mask).IsEqualTo(Cells.Bit(1));
        await Assert.That(sampler.Unrank(1)[0].Mask).IsEqualTo(Cells.Bit(9));
        await Assert.That(sampler.Unrank(2)[0].Mask).IsEqualTo(Cells.Bit(0));
        await Assert.That(sampler.Graph.UsesUInt64).IsTrue();
        var placements = sampler.Geometry.Placements.ToArray();
        for (int i = 1; i < placements.Length; i++)
            await Assert
                .That(
                    placements[i - 1].Kind < placements[i].Kind
                        || (
                            placements[i - 1].Kind == placements[i].Kind
                            && placements[i - 1].Mask < placements[i].Mask
                        )
                )
                .IsTrue();
    }

    [Test]
    public async Task EveryTinyRankIsAnIndependentTypedBoardExactlyOnce()
    {
        var cases = new[]
        {
            new Preset("labels"u8, new(1, 2, 1), new(1, 2, 1), new(1, 1, 0)),
            new Preset("partitions"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0)),
            new Preset("mixed"u8, new(1, 1, 2), new(1, 2, 1), new(2, 2, 0)),
            new Preset("empty"u8, new(1, 1, 0), new(1, 1, 0), new(1, 1, 0)),
        };
        ulong available = Cells.Rectangle(0, 0, 2, 3);
        foreach (var preset in cases)
        {
            var expected = Enumerate(preset, available);
            var sampler = new CompiledSampler(preset, available);
            await Assert.That(sampler.Total).IsEqualTo((UInt128)expected.Count);
            var actual = new HashSet<string>();
            for (UInt128 rank = 0; rank < sampler.Total; rank++)
            {
                var board = sampler.Unrank(rank);
                await Assert.That(sampler.Rank(board)).IsEqualTo(rank);
                await Assert.That(actual.Add(Key(board))).IsTrue();
            }
            await Assert.That(actual.SetEquals(expected)).IsTrue();
            await Assert.That(actual.Contains(Key(sampler.Sample()))).IsTrue();
            await Assert
                .That(() => sampler.Unrank(sampler.Total))
                .Throws<ArgumentOutOfRangeException>();
        }
    }

    [Test]
    public async Task RejectsBadBoardsCancellationAndBuildBudgets()
    {
        var preset = new Preset("tiny"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        ulong available = Cells.Rectangle(0, 0, 2, 3);
        var sampler = new CompiledSampler(preset, available);
        await Assert.That(() => sampler.Rank([new(0, 3), new(0, 3)])).Throws<ArgumentException>();
        await Assert.That(() => sampler.Rank([])).Throws<ArgumentException>();
        await Assert
            .That(() => new CompiledSampler(preset, available, maxStates: 1))
            .Throws<SamplerLimitException>();
        await Assert
            .That(() => new CompiledSampler(preset, available, maxEdges: 1))
            .Throws<SamplerLimitException>();
        await Assert
            .That(() =>
                new CompiledSampler(
                    preset,
                    available,
                    cancellationToken: new CancellationToken(true)
                )
            )
            .Throws<OperationCanceledException>();
        var impossible = new CompiledSampler(preset, 1);
        await Assert.That(impossible.Total).IsEqualTo((UInt128)0);
        await Assert.That(() => impossible.Unrank(0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => impossible.Sample()).Throws<InvalidOperationException>();
    }

    private static string Key(Placement[] board)
    {
        Array.Sort(
            board,
            static (a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : a.Mask.CompareTo(b.Mask)
        );
        return string.Join(";", board.Select(p => $"{p.Kind}:{p.Mask}"));
    }

    // Independent row-major rectangle generation and increasing same-kind combinations.
    private static HashSet<string> Enumerate(Preset preset, ulong available)
    {
        var candidates = new List<Placement>[3];
        for (int kind = 0; kind < 3; kind++)
        {
            candidates[kind] = [];
            var shape = preset.Kinds[kind];
            var masks = new HashSet<ulong>();
            for (int rotation = 0; rotation < 2; rotation++)
            {
                int height = rotation == 0 ? shape.Height : shape.Width;
                int width = rotation == 0 ? shape.Width : shape.Height;
                for (int row = 0; row + height <= 5; row++)
                for (int column = 0; column + width <= 9; column++)
                {
                    ulong mask = 0;
                    for (int r = row; r < row + height; r++)
                    for (int c = column; c < column + width; c++)
                        mask |= 1UL << (r * 9 + c);
                    if ((mask & ~available) == 0 && masks.Add(mask))
                        candidates[kind].Add(new(kind, mask));
                }
            }
        }
        var result = new HashSet<string>();
        var board = new List<Placement>();
        void Visit(int kind, int left, int start, ulong occupied)
        {
            if (left == 0)
            {
                if (kind == 2)
                    result.Add(Key(board.ToArray()));
                else
                    Visit(kind + 1, preset.Kinds[kind + 1].Count, 0, occupied);
                return;
            }
            for (int id = start; id < candidates[kind].Count; id++)
            {
                var placement = candidates[kind][id];
                if ((placement.Mask & occupied) != 0)
                    continue;
                board.Add(placement);
                Visit(kind, left - 1, id + 1, occupied | placement.Mask);
                board.RemoveAt(board.Count - 1);
            }
        }
        Visit(0, preset.Kinds[0].Count, 0, 0);
        return result;
    }
}
