using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class ContinuationTests
{
    [Test]
    public void GraphThresholdsAreOptIn()
    {
        var parameters = typeof(ContinuationSolver).GetConstructors().Single().GetParameters();
        foreach (var parameter in parameters.Skip(2))
            Check(
                parameter.HasDefaultValue && parameter.DefaultValue is null,
                "Graph threshold must be opt-in."
            );
    }

    [Test]
    public async Task EveryTinyTopActionMatchesIndependentWorldRecursionAcrossWorkers()
    {
        foreach (bool typed in new[] { false, true })
        {
            var preset = new Preset(
                "continuation-tiny"u8,
                new(1, 2, typed ? 1 : 2),
                new(1, 2, typed ? 1 : 0),
                new(1, 1, 0)
            );
            var worlds = Worlds(typed);
            foreach (int workers in new[] { 1, 8 })
            {
                await using var scheduler = new CpuScheduler(workers, queueCapacity: 1);
                foreach (int empty in new[] { -1, 0, 1, 2, 9, 10, 11 })
                {
                    var possible =
                        empty < 0
                            ? worlds
                            : worlds
                                .Where(w => w.All(p => (p.Mask & (1UL << empty)) == 0))
                                .ToArray();
                    if (possible.Length == 0)
                        continue;
                    ulong opened = Cells.All & ~Cells.Rectangle(0, 0, 2, 3);
                    if (empty >= 0)
                        opened |= 1UL << empty;
                    var state = new PublicState(preset, opened);
                    var parent = await scheduler.RunAsync(
                        (arena, token) => ExactKernel.Analyze(state, arena, token)
                    );
                    int[] top = Top(parent);
                    Array.Reverse(top);
                    var result = await new ContinuationSolver(scheduler).SolveAsync(
                        state,
                        parent,
                        top
                    );
                    Check(
                        result.Choices.Length == top.Length,
                        "A maximum-hit root action was dropped."
                    );
                    foreach (var choice in result.Choices.ToArray())
                        Check(
                            choice.Cost == (UInt128)Cost(possible, choice.Cell),
                            "DAG cost differs from independent all-world recursion."
                        );
                    var bounded = await new ContinuationSolver(
                        scheduler,
                        graphNodeThreshold: 1,
                        graphBytesThreshold: 64L * 1024 * 1024 + 32
                    ).SolveBoundedAsync(state, parent, top);
                    Check(
                        result.Choices.SequenceEqual(bounded.Choices),
                        "Bounded exact recurrence differs from DAG or world recursion."
                    );
                    Check(
                        bounded.Fallback is null
                            ? bounded.AllocatedNodeCount <= 1
                            : bounded.CacheCapacity == 1 && bounded.CountCacheCapacity == 1,
                        "Forced fallback did not use its bounded cache."
                    );
                    Check(
                        result.EdgeCount >= result.NodeCount
                            && result.AnalysisCount >= result.NodeCount,
                        "DAG counters omitted retained branches or analyses."
                    );
                    Check(
                        scheduler.Snapshot.ActiveReservedBytes == 0,
                        "Continuation retained an active worker reservation."
                    );
                }
            }
        }
    }

    [Test]
    public async Task PackedCacheAndChildProbesPreserveAllThreeTypedCounts()
    {
        var preset = new Preset("continuation-packed"u8, new(1, 2, 1), new(1, 1, 1), new(1, 2, 1));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 4));
        await using var scheduler = new CpuScheduler(1);
        var parent = await scheduler.RunAsync(
            (arena, token) => ExactKernel.Analyze(state, arena, token)
        );
        int[] top = Top(parent);
        var expected = await new ContinuationSolver(scheduler).SolveAsync(
            state,
            parent,
            top
        );
        foreach (long bytes in new[] { 32L, 64L, 65536L })
        {
            var actual = await new ContinuationSolver(
                scheduler,
                graphNodeThreshold: 1,
                graphBytesThreshold: 64L * 1024 * 1024 + bytes
            ).SolveBoundedAsync(state, parent, top);
            Check(
                actual.Choices.SequenceEqual(expected.Choices),
                "Packed cache conflated typed child states."
            );
            Check(
                actual.RetainedEstimatedBytes <= 64L * 1024 * 1024 + bytes,
                "Packed caches exceeded their budget."
            );
            if (bytes == 64)
                Check(
                    actual.CacheCapacity == 2 && actual.CountCacheCapacity == 2,
                    "Two compact entries in each cache must fit the old one-entry budget."
                );
            if (bytes == 32)
                Check(
                    actual.CacheCapacity == 1 && actual.CountCacheCapacity == 1,
                    "Packed cache entries must fit the 32-byte narrow minimum."
                );
        }
    }

    [Test]
    public async Task WidePresetBoundRetainsWideCostsOnSmallRecoveredState()
    {
        foreach (var preset in Presets.All)
            Check(
                ContinuationCounter.FitsUInt64(preset, Cells.Count),
                "Published preset costs should fit UInt64."
            );
        var widePreset = new Preset(
            "continuation-wide-cost"u8,
            new(1, 1, 5),
            new(1, 1, 5),
            new(1, 1, 5)
        );
        Check(
            !ContinuationCounter.FitsUInt64(widePreset, Cells.Count),
            "Wide preset must retain UInt128 costs."
        );
        Check(
            ContinuationCounter.FitsUInt64(widePreset),
            "Fixture world counts should fit UInt64."
        );
        var discovered = new Placement[12];
        for (int kind = 0; kind < 3; kind++)
        for (int item = 0; item < 4; item++)
            discovered[kind * 4 + item] = new(kind, 1UL << (kind * 4 + item));
        var state = new PublicState(widePreset, Cells.All & ~(63UL << 39), discovered);
        await using var scheduler = new CpuScheduler(1);
        var parent = await scheduler.RunAsync(
            (arena, token) => ExactKernel.Analyze(state, arena, token)
        );
        int[] top = Top(parent);
        var expected = await new ContinuationSolver(scheduler).SolveAsync(
            state,
            parent,
            top
        );
        var actual = await new ContinuationSolver(
            scheduler,
            graphNodeThreshold: 1,
            graphBytesThreshold: 64L * 1024 * 1024 + 48
        ).SolveBoundedAsync(state, parent, top);
        Check(
            actual.Fallback is not null
                && actual.CacheCapacity == 1
                && actual.CountCacheCapacity == 1,
            "Wide costs and narrow counts must retain 32-byte and 16-byte cache entries."
        );
        Check(
            actual.Choices.SequenceEqual(expected.Choices),
            "Wide selected costs differ from the DAG."
        );
    }

    [Test]
    public async Task PeakLiveStateBudgetPreservesCostsAndRejectsOneByteLess()
    {
        var preset = new Preset(
            "continuation-live-budget"u8,
            new(1, 2, 2),
            new(1, 1, 0),
            new(1, 1, 0)
        );
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 3));
        await using var scheduler = new CpuScheduler(1, queueCapacity: 1);
        var parent = await scheduler.RunAsync(
            (arena, token) => ExactKernel.Analyze(state, arena, token)
        );
        int[] top = Top(parent);
        var reference = await new ContinuationSolver(scheduler).SolveAsync(
            state,
            parent,
            top
        );
        Check(
            reference.Fallback is null
                && reference.PeakLiveStateCount > 0
                && reference.PeakLiveStateCount <= reference.AllocatedNodeCount,
            "Invalid live-state peak."
        );
        Check(
            reference.RetainedEstimatedBytes
                == 64L * 1024 * 1024
                    + 512L * reference.AllocatedNodeCount
                    + 32L * reference.EdgeCount,
            "Expanded states retained their reservation."
        );
        Check(
            reference.EstimatedBytes
                < 64L * 1024 * 1024
                    + 1536L * reference.AllocatedNodeCount
                    + 32L * reference.EdgeCount,
            "Released states did not reduce the admission peak."
        );
        var bounded = await new ContinuationSolver(
            scheduler,
            graphBytesThreshold: reference.EstimatedBytes
        ).SolveAsync(state, parent, top);
        Check(
            reference.Choices.SequenceEqual(bounded.Choices)
                && reference.BestCell == bounded.BestCell,
            "Live-state admission changed costs or selection."
        );
        var fallback = await new ContinuationSolver(
            scheduler,
            graphBytesThreshold: reference.EstimatedBytes - 1
        ).SolveAsync(state, parent, top);
        Check(
            fallback.Fallback?.Resource == ContinuationResource.Bytes
                && fallback.Fallback.Requested == reference.EstimatedBytes
                && fallback.Choices.SequenceEqual(reference.Choices),
            "Graph threshold did not preserve exact costs and its diagnostic."
        );
    }

    [Test]
    public async Task LimitsCancellationAndMissingRootActionsReturnNoPartialResult()
    {
        var preset = new Preset("continuation-limits"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 3));
        await using var scheduler = new CpuScheduler(1, queueCapacity: 1);
        var parent = await scheduler.RunAsync(
            (arena, token) => ExactKernel.Analyze(state, arena, token)
        );
        int[] top = Top(parent);
        var forced = await new ContinuationSolver(
            scheduler,
            graphNodeThreshold: 1,
            graphBytesThreshold: 128L * 1024 * 1024
        ).SolveBoundedAsync(state, parent, top);
        Check(
            forced.Fallback?.Resource == ContinuationResource.Nodes && forced.CacheCapacity > 0,
            "Node limit did not activate bounded recurrence."
        );
        var edgeFallback = await new ContinuationSolver(
            scheduler,
            graphEdgeThreshold: 1,
            graphBytesThreshold: 64L * 1024 * 1024 + 16384
        ).SolveAsync(state, parent, top);
        Check(
            edgeFallback.Fallback?.Resource == ContinuationResource.Edges
                && edgeFallback.Choices.SequenceEqual(forced.Choices),
            "Edge threshold changed exact continuation costs."
        );
        var tinyCache = await new ContinuationSolver(
            scheduler,
            graphNodeThreshold: 1,
            graphBytesThreshold: 1
        ).SolveAsync(state, parent, top);
        Check(
            tinyCache.Choices.SequenceEqual(forced.Choices)
                && tinyCache.CacheCapacity == 1
                && tinyCache.CountCacheCapacity == 1,
            "Tiny cache threshold changed exact continuation costs."
        );
        await Reject<OperationCanceledException>(() =>
            new ContinuationSolver(scheduler, graphNodeThreshold: 1).SolveBoundedAsync(
                state,
                parent,
                top,
                new CancellationToken(true)
            )
        );
        await Reject<ArgumentException>(() =>
            new ContinuationSolver(scheduler).SolveAsync(
                state,
                parent,
                top.AsMemory(0, top.Length - 1)
            )
        );
        await Reject<OperationCanceledException>(() =>
            new ContinuationSolver(scheduler).SolveAsync(
                state,
                parent,
                top,
                new CancellationToken(true)
            )
        );
        Check(
            scheduler.Snapshot.ActiveReservedBytes == 0,
            "Failure left an active worker reservation."
        );
        var recovered = await new ContinuationSolver(scheduler).SolveAsync(
            state,
            parent,
            top
        );
        Check(
            recovered.Choices.Length == top.Length,
            "Scheduler could not be reused after a failed DAG."
        );
    }

    [Test]
    [Explicit]
    [Category("Stress")]
    public async Task FixedPs17AllRootCostsMatchEstablishedExactNumerators()
    {
        var preset = new Preset("PS17"u8, new(1, 2, 6), new(1, 3, 4), new(1, 4, 2));
        var state = new PublicState(
            preset,
            8813306831886UL,
            [new(1, 14), new(1, 57344), new(2, 8813306511360UL)]
        );
        await using var scheduler = new CpuScheduler(8);
        var parent = await scheduler.RunAsync(
            (arena, token) => ExactKernel.Analyze(state.RecoverAll(), arena, token)
        );
        var result = await new ContinuationSolver(scheduler).SolveAsync(
            state.RecoverAll(),
            parent,
            Top(parent)
        );
        Check(result.Choices.Length == 2, "Fixed tail lost one of its two maximum-hit roots.");
        foreach (var choice in result.Choices.ToArray())
        {
            UInt128 expected = choice.Cell switch
            {
                6 => 85119921,
                26 => 85119495,
                _ => throw new InvalidOperationException("Unexpected fixed root cell."),
            };
            Check(choice.Cost == expected, "Fixed PS17 original-continuation numerator changed.");
        }
        Check(result.BestCell == 26, "Fixed PS17 action changed.");
        Check(
            result.NodeCount <= 764071 && result.EdgeCount <= 2140229,
            "Exact-support normalization unexpectedly grew the geometric-key DAG."
        );
        Check(
            result.AllocatedNodeCount >= result.NodeCount && result.AllocatedNodeCount <= 1_000_000,
            "Allocated node count exceeded the admitted node limit."
        );
        Check(
            result.EstimatedBytes <= 2L * 1024 * 1024 * 1024,
            "Continuation logical estimate exceeded the admitted byte limit."
        );
    }

    private static int[] Top(ExactAnalysis parent)
    {
        UInt128 max = 0;
        foreach (int cell in Cells.Indices(parent.G))
            if (parent.Hits[cell] > max)
                max = parent.Hits[cell];
        var top = new List<int>();
        foreach (int cell in Cells.Indices(parent.G))
            if (parent.Hits[cell] == max)
                top.Add(cell);
        return top.ToArray();
    }

    private static Placement[][] Worlds(bool typed)
    {
        List<ulong> masks = [];
        for (int r = 0; r < 2; r++)
        for (int c = 0; c < 3; c++)
        {
            if (c < 2)
                masks.Add((1UL << (9 * r + c)) | (1UL << (9 * r + c + 1)));
            if (r == 0)
                masks.Add((1UL << c) | (1UL << (9 + c)));
        }
        var worlds = new List<Placement[]>();
        for (int i = 0; i < masks.Count; i++)
        for (int j = typed ? 0 : i + 1; j < masks.Count; j++)
            if ((masks[i] & masks[j]) == 0)
                worlds.Add([new(0, masks[i]), new(typed ? 1 : 0, masks[j])]);
        return worlds.ToArray();
    }

    private static int Cost(Placement[][] worlds, int? first = null)
    {
        if (worlds[0].Length == 0)
            return 0;
        int[] hits = Enumerable
            .Range(0, 45)
            .Select(c => worlds.Count(w => w.Any(p => (p.Mask & (1UL << c)) != 0)))
            .ToArray();
        int cell = first ?? Array.IndexOf(hits, hits.Max());
        int cost = worlds.Length - hits[cell];
        foreach (
            var group in worlds.GroupBy(w => w.FirstOrDefault(p => (p.Mask & (1UL << cell)) != 0))
        )
            cost += Cost(group.Select(w => w.Where(p => p != group.Key).ToArray()).ToArray());
        return cost;
    }

    private static async Task Reject<T>(Func<Task<ContinuationResult>> action)
        where T : Exception
    {
        try
        {
            await action();
        }
        catch (T error)
        {
            if (error is ContinuationResourceLimitException limit)
            {
                Check(
                    limit.Limit == 1 && limit.Requested > limit.Limit,
                    "Limit amounts were not captured."
                );
                Check(
                    limit.EstimatedBytes > 0 && limit.NodeCount >= 0 && limit.EdgeCount >= 0,
                    "Resource counters were not captured."
                );
                Check(
                    limit.Message.Contains(
                        $"Requested={limit.Requested}",
                        StringComparison.Ordinal
                    ),
                    "Diagnostic message omitted requested amount."
                );
            }

            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
