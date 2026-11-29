using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class ExactKernelTests
{
    [Test]
    public async Task DefaultArenaHasNoStoppingBudgetAndFullGeometryCacheKeepsWorking()
    {
        using var arena = new WorkerArena();
        await Assert.That(arena.MaxBytes).IsNull();
        await Assert.That(arena.MaxStates).IsNull();
        arena.Begin();
        await Assert.That(() => arena.Reserve(-1)).Throws<ArgumentOutOfRangeException>();
        const long beyondFormerByteLimit = 256L * 1024 * 1024 + 1;
        arena.Reserve(beyondFormerByteLimit);
        for (int i = 0; i < 32; i++)
            arena.Add(new((ulong)i, 1, 0), 1);
        for (int i = 0; i < 17; i++)
        {
            var preset = new Preset(
                "geometry-cache"u8,
                new(1 + i / 9, 1 + i % 9, 0),
                new(1, 1, 0),
                new(1, 1, 0)
            );
            await Assert.That(arena.Geometry(preset).Preset.ValueEquals(preset)).IsTrue();
        }
        await Assert.That(arena.TemporaryBytes).IsEqualTo(beyondFormerByteLimit + 65536);
        await Assert
            .That(arena.PeakReservedBytes >= arena.RetainedBytes + arena.TemporaryBytes)
            .IsTrue();
        arena.Reset();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task SmallJobsReleaseOversizedBucketsWithoutLosingWarmResults()
    {
        using var arena = new WorkerArena();
        PrimeMemoCapacity(arena, 5000);
        long retained = arena.RetainedBytes;
        // The scheduler resets again after the kernel; an idle reset must not discard a useful cache.
        arena.Reset();
        await Assert.That(arena.RetainedBytes).IsEqualTo(retained);
        var preset = new Preset("small-after-large"u8, new(1, 1, 3), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 1, 4));
        using var fresh = new WorkerArena();
        var expected = ExactKernel.Analyze(state, fresh);
        for (int i = 0; i < 3; i++)
            await Equal(ExactKernel.Analyze(state, arena), expected);
        await Assert.That(arena.RetainedBytes < retained / 4).IsTrue();
        await Assert.That(arena.Memo.Count).IsEqualTo(0);
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task PureObservationRetriesOnceWhenOldMemoCapacityBlocksAFreshFittingJob()
    {
        var preset = new Preset("cold-retry"u8, new(1, 1, 3), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        var kernel = new ObservationKernel();
        using var fresh = new WorkerArena(600_000);
        var expected = kernel.Evaluate(state, fresh);
        using var warm = new WorkerArena(600_000);
        PrimeMemoCapacity(warm, 1000);
        var actual = kernel.Evaluate(state, warm);
        await Assert.That(warm.ColdRetryCount).IsEqualTo(1L);
        await Equal(actual.Parent, expected.Parent);
        var expectedHits = expected.HitChildren.ToArray();
        var expectedMisses = expected.MissChildren.ToArray();
        for (int i = 0; i < actual.HitChildren.Length; i++)
        {
            var child = actual.HitChildren[i];
            await Assert.That(child.Placement).IsEqualTo(expectedHits[i].Placement);
            await Assert
                .That(
                    child
                        .Summary.Hits.ToArray()
                        .SequenceEqual(expectedHits[i].Summary.Hits.ToArray())
                )
                .IsTrue();
        }
        for (int i = 0; i < actual.MissChildren.Length; i++)
        {
            var child = actual.MissChildren[i];
            await Assert.That(child.Cell).IsEqualTo(expectedMisses[i].Cell);
            await Assert
                .That(
                    child
                        .Summary.Hits.ToArray()
                        .SequenceEqual(expectedMisses[i].Summary.Hits.ToArray())
                )
                .IsTrue();
        }
        await Assert.That(actual.WasApproximate).IsEqualTo(expected.WasApproximate);
        await Assert.That(warm.ActiveReservedBytes).IsEqualTo(0L);
        await Assert.That(warm.PeakReservedBytes <= warm.MaxBytes).IsTrue();
    }

    [Test]
    public async Task ParentDelegationRetriesOnlyOnceAndOtherFailuresAreNotRetried()
    {
        var preset = new Preset("parent-retry"u8, new(1, 1, 3), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        using var arena = new WorkerArena(380_000);
        PrimeMemoCapacity(arena, 500);
        var result = ExactKernel.Analyze(state, arena);
        await Assert.That(result.Total).IsEqualTo((UInt128)14190);
        await Assert.That(arena.ColdRetryCount).IsEqualTo(1L);
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);

        using var tooSmall = new WorkerArena(1);
        await Assert
            .That(() => new ObservationKernel().Evaluate(state, tooSmall))
            .Throws<ObservationResourceLimitException>();
        await Assert.That(tooSmall.ColdRetryCount).IsEqualTo(0L);
        using var limited = new WorkerArena(maxStates: 1);
        var empty = new Preset("empty-cache"u8, new(1, 1, 0), new(1, 1, 0), new(1, 1, 0));
        ExactKernel.Analyze(new(empty), limited);
        PrimeMemoCapacity(limited, 1);
        await Assert
            .That(() => ExactKernel.Analyze(state, limited))
            .Throws<ObservationResourceLimitException>();
        await Assert.That(limited.ColdRetryCount).IsEqualTo(1L);
        await Assert.That(limited.ActiveReservedBytes).IsEqualTo(0L);

        using var canceled = new WorkerArena();
        PrimeMemoCapacity(canceled, 1);
        await Assert
            .That(() => ExactKernel.Analyze(state, canceled, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(canceled.ColdRetryCount).IsEqualTo(0L);
        var pair = new Preset("invalid-pair"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        await Assert
            .That(() => ExactKernel.Analyze(new(pair, Cells.All & ~3UL), canceled))
            .Throws<InvalidOperationException>();
        await Assert.That(canceled.ColdRetryCount).IsEqualTo(0L);
        canceled.Begin();
        await Assert.That(() => canceled.TrimIdle()).Throws<InvalidOperationException>();
        canceled.Reset();
        canceled.TrimIdle();
        await Assert.That(canceled.RetainedBytes).IsEqualTo(0L);
    }

    private static void PrimeMemoCapacity(WorkerArena arena, int entries)
    {
        arena.Begin();
        for (int i = 0; i < entries; i++)
            arena.Add(new((ulong)i + 1, 1, 0), 1);
        arena.Reset();
    }

    [Test]
    public async Task TinySingleAndTypedPairsMatchReferenceAcrossEveryRegion()
    {
        ItemKind[][] fixtures =
        [
            [new(1, 2, 0), new(1, 1, 0), new(1, 1, 0)],
            [new(1, 2, 1), new(1, 1, 0), new(1, 1, 0)],
            [new(1, 2, 2), new(1, 1, 0), new(1, 1, 0)],
            [new(1, 2, 1), new(1, 2, 1), new(1, 1, 0)],
            [new(1, 2, 1), new(1, 1, 1), new(1, 1, 0)],
        ];
        using var arena = new WorkerArena();
        foreach (var kinds in fixtures)
        {
            var preset = new Preset("tiny-exact"u8, kinds);
            var reference = new ReferenceInference(preset);
            for (int subset = 0; subset < 64; subset++)
            {
                ulong region = 0;
                for (int bit = 0; bit < 6; bit++)
                    if ((subset & (1 << bit)) != 0)
                        region |= 1UL << (bit / 3 * 9 + bit % 3);
                var state = new PublicState(preset, Cells.All & ~region);
                ExactAnalysis expected;
                try
                {
                    expected = reference.Analyze(state);
                }
                catch (InconsistentPublicStateException)
                {
                    await Assert
                        .That(() => ExactKernel.Analyze(state, arena))
                        .Throws<InconsistentPublicStateException>();
                    continue;
                }
                var actual = ExactKernel.Analyze(state, arena);
                await Equal(actual, expected);
                await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
                await Assert.That(arena.PeakReservedBytes >= arena.RetainedBytes).IsTrue();
            }
        }
    }

    [Test]
    public async Task ExactParentPathMatchesFullObservationAndSharesGeometryAcrossCounts()
    {
        var preset = new Preset("parent"u8, new(1, 2, 3), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 3));
        using var arena = new WorkerArena();
        var exact = ExactKernel.Analyze(state, arena);
        var bundle = new ObservationKernel().Evaluate(state, arena);
        await Equal(exact, bundle.Parent);
        arena.Begin();
        var first = arena.Geometry(preset);
        var otherCounts = new Preset("other-counts"u8, new(1, 2, 2), new(1, 1, 1), new(1, 1, 0));
        var second = arena.Geometry(otherCounts);
        await Assert.That(ReferenceEquals(first, second)).IsTrue();
        arena.Reset();
        var frozen = exact.Hits.ToArray();
        ExactKernel.Analyze(new(otherCounts), arena);
        await Assert.That(exact.Hits.ToArray().SequenceEqual(frozen)).IsTrue();
    }

    [Test]
    public async Task ParentScratchReusePreservesTypedPosteriorsAndOwnedResults()
    {
        var preset = new Preset("parent-scratch"u8, new(1, 1, 1), new(1, 2, 1), new(1, 1, 1));
        var reference = new ReferenceInference(preset);
        using var arena = new WorkerArena();
        var saved = new List<(ExactAnalysis Actual, ExactAnalysis Expected)>();
        for (int subset = 63; subset > 0; subset--)
        {
            ulong region = 0;
            for (int bit = 0; bit < 6; bit++)
                if ((subset & (1 << bit)) != 0)
                    region |= 1UL << (bit / 3 * Cells.Columns + bit % 3);
            var state = new PublicState(preset, Cells.All & ~region);
            ExactAnalysis expected;
            try
            {
                expected = reference.Analyze(state);
            }
            catch (InconsistentPublicStateException)
            {
                await Assert
                    .That(() => ExactKernel.Analyze(state, arena))
                    .Throws<InconsistentPublicStateException>();
                continue;
            }
            var actual = ExactKernel.Analyze(state, arena);
            await Equal(actual, expected);
            await Equal(new ObservationKernel().Evaluate(state, arena).Parent, expected);
            saved.Add((actual, expected));
        }
        foreach (var (actual, expected) in saved)
            await Equal(actual, expected);
        await Assert.That(saved.Count > 1).IsTrue();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task ParentOnlyPs17UsesNoFloatMatrices()
    {
        using var arena = new WorkerArena();
        var result = ExactKernel.Analyze(new(Presets.All[4]), arena);
        await Assert.That(result.Total).IsEqualTo((UInt128)1_361_335_421_122);
        await Assert.That(arena.RetainedBytes < 64L * 1024 * 1024).IsTrue();
        await Assert.That(arena.PeakReservedBytes >= arena.RetainedBytes).IsTrue();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task PressureEvictsOnlyUnborrowedScratchAndEmptyMemo()
    {
        using var arena = new WorkerArena(4L * 1024 * 1024);
        arena.Begin();
        arena.Scratch<float>(0, 262144);
        arena.Scratch<float>(1, 262144);
        arena.Reset();
        arena.Begin();
        var borrowed = arena.Scratch<uint>(0, 262144);
        borrowed[0] = 123;
        arena.Scratch<uint>(1, 262144);
        await Assert.That(borrowed[0]).IsEqualTo(123U);
        await Assert.That(arena.RetainedBytes < 3L * 1024 * 1024).IsTrue();
        await Assert.That(arena.PeakReservedBytes <= arena.MaxBytes).IsTrue();
        arena.Reset();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);

        using var tiny = new WorkerArena(4096);
        tiny.Begin();
        tiny.Add(new(0, 1, 0), 1);
        tiny.Reset();
        tiny.Begin();
        tiny.Reserve(3000);
        await Assert.That(tiny.RetainedBytes).IsEqualTo(0L);
        await Assert.That(tiny.PeakReservedBytes <= tiny.MaxBytes).IsTrue();
        tiny.Reset();
    }

    [Test]
    public async Task CancellationAndImpossiblePairLeaveArenaReusable()
    {
        var preset = new Preset("impossible"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~3UL);
        using var arena = new WorkerArena();
        await Assert
            .That(() => ExactKernel.Analyze(state, arena, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert
            .That(() => ExactKernel.Analyze(state, arena))
            .Throws<InconsistentPublicStateException>();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
        var valid = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 2));
        await Assert.That(ExactKernel.Analyze(valid, arena).Total).IsEqualTo((UInt128)2);
    }

    private static async Task Equal(ExactAnalysis actual, ExactAnalysis expected)
    {
        await Assert.That(actual.Total).IsEqualTo(expected.Total);
        await Assert.That(actual.W).IsEqualTo(expected.W);
        await Assert.That(actual.G).IsEqualTo(expected.G);
        await Assert.That(actual.Hits.ToArray().SequenceEqual(expected.Hits.ToArray())).IsTrue();
        await Assert
            .That(actual.Candidates.ToArray().SequenceEqual(expected.Candidates.ToArray()))
            .IsTrue();
    }
}
