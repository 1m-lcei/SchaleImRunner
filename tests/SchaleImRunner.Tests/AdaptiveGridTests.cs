using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class AdaptiveGridTests
{
    [Test]
    public void CompletedWorldMassesOverrideUnweightedPlacementCounts()
    {
        var preset = new Preset("grid-masses"u8, new(1, 2, 1), new(2, 2, 1), new(1, 2, 0));
        ulong region = Cells.Rectangle(0, 0, 1, 4) | Cells.Rectangle(2, 6, 2, 2);
        var state = State(preset, region);
        var worlds = Worlds(preset, region);
        Equal(3, worlds.Length);
        var analysis = new ReferenceInference(preset).Analyze(state);
        var candidates = analysis.Candidates.ToArray();
        Equal(2, candidates.Count(p => (p.Placement.Mask & (1UL << 1)) != 0));
        Equal(1, candidates.Count(p => (p.Placement.Mask & (1UL << 25)) != 0));
        Equal(2, (int)analysis.Hits[1]);
        Equal(3, (int)analysis.Hits[25]);
        Equal(25, GridRolloutPolicy.SelectHit(preset, analysis));
        CheckPosterior(state, worlds);
    }

    [Test]
    public async Task RuntimeAndReferenceRecomputeAfterMissesAndTypedDiscoveries()
    {
        var preset = new Preset("grid-observations"u8, new(1, 2, 2), new(1, 2, 1), new(1, 3, 0));
        ulong region = Cells.Rectangle(0, 0, 2, 4);
        var root = State(preset, region);
        var worlds = Worlds(preset, region);
        var analysis = new ReferenceInference(preset).Analyze(root);
        int first = OracleSelect(preset, worlds, root.Unknown);
        Equal(first, GridRolloutPolicy.SelectHit(preset, analysis));
        await using var broker = Broker();
        var runtime = new PolicyEvaluator(preset, broker);
        await CheckRuntime(root, runtime);

        var misses = worlds.Where(w => w.All(p => (p.Mask & (1UL << first)) == 0)).ToArray();
        Check(misses.Length > 0, "Fixture must have an empty observation.");
        var miss = root.Observe(first, null);
        CheckPosterior(miss, misses);
        await CheckRuntime(miss, runtime);
        int reranked = StaleSelect(miss) != OracleSelect(preset, misses, miss.Unknown) ? 1 : 0;

        int hitBranches = 0;
        foreach (
            Placement hit in worlds
                .SelectMany(w => w)
                .Distinct()
                .Where(p => (p.Mask & (1UL << first)) != 0)
        )
        {
            var survivors = worlds
                .Where(w => w.Contains(hit))
                .Select(w => w.Where(p => p != hit).ToArray())
                .ToArray();
            var child = root.Observe(first, hit).RecoverAll();
            Equal(2, child.RemainingCount);
            CheckPosterior(child, survivors);
            await CheckRuntime(child, runtime);
            if (StaleSelect(child) != OracleSelect(preset, survivors, child.Unknown))
                reranked++;
            hitBranches++;
        }
        Check(hitBranches > 1, "Fixture must distinguish concrete typed hit observations.");
        Check(reranked > 0, "Fixture must require a changed posterior ranking.");

        int StaleSelect(PublicState child) =>
            Enumerable
                .Range(0, Cells.Count)
                .Where(c =>
                    ((ReferencePolicyEvaluator.GridFor(preset) & child.Unknown) & (1UL << c)) != 0
                )
                .OrderByDescending(c => Hits(worlds, c))
                .ThenBy(c => c)
                .First();
    }

    [Test]
    public void RecoveringSmallShapeKeepsInitialMeshAndCoordinateTieBreak()
    {
        var preset = new Preset("grid-fixed"u8, new(1, 2, 1), new(2, 2, 2), new(2, 2, 0));
        var domino = new Placement(0, Cells.Rectangle(0, 0, 1, 2));
        ulong region = domino.Mask | Cells.Rectangle(2, 4, 2, 5);
        var state = State(preset, region).Observe(0, domino).RecoverAll();
        var analysis = new ReferenceInference(preset).Analyze(state);
        Equal(2, state.RemainingCount);
        Equal(22, BitOperations.PopCount(ReferencePolicyEvaluator.GridFor(preset)));
        Equal(23, GridRolloutPolicy.SelectHit(preset, analysis));
        // Replacing the initial checkerboard by the eight-cell mesh would pick row 4.
        var changed = new Preset("changed-mesh"u8, new(2, 2, 0), new(2, 2, 2), new(2, 2, 0));
        var changedAnalysis = new ReferenceInference(changed).Analyze(
            State(changed, state.Unknown)
        );
        Equal(32, GridRolloutPolicy.SelectHit(changed, changedAnalysis));
    }

    [Test]
    public void TinyTypedAndRepeatedWorldsPreserveAllMeshBoundsAndHaveAnImprovementWitness()
    {
        int improvements = 0;
        foreach (
            var fixture in new[]
            {
                (
                    new Preset("grid-eight"u8, new(2, 2, 2), new(2, 2, 0), new(2, 2, 0)),
                    Cells.Rectangle(0, 0, 2, 5),
                    8
                ),
                (
                    new Preset("grid-fifteen"u8, new(1, 3, 2), new(1, 3, 0), new(1, 3, 0)),
                    Cells.Rectangle(0, 0, 1, 7),
                    15
                ),
                (
                    new Preset("grid-repeated"u8, new(1, 2, 2), new(1, 2, 0), new(1, 2, 0)),
                    Cells.Rectangle(0, 0, 2, 4),
                    22
                ),
                (
                    new Preset("grid-typed"u8, new(1, 2, 1), new(1, 2, 1), new(1, 2, 0)),
                    Cells.Rectangle(0, 0, 2, 4) & ~2UL,
                    22
                ),
            }
        )
        {
            var (preset, region, size) = fixture;
            Equal(size, BitOperations.PopCount(ReferencePolicyEvaluator.GridFor(preset)));
            var worlds = Worlds(preset, region);
            Check(worlds.Length > 0, "No tiny completed worlds.");
            var root = State(preset, region);
            CheckPosterior(root, worlds);
            int legacy = 0,
                adaptive = 0;
            foreach (var world in worlds)
            {
                legacy += Misses(root, world, StrategyId.G07);
                adaptive += Misses(root, world, StrategyId.G10);
            }
            if (preset.Id.SequenceEqual("grid-repeated"u8))
            {
                Equal(29, worlds.Length);
                Equal(37, legacy);
                Equal(33, adaptive);
            }
            if (preset.Id.SequenceEqual("grid-typed"u8))
            {
                Equal(26, worlds.Length);
                Equal(18, legacy);
                Equal(16, adaptive);
            }
            if (adaptive < legacy)
                improvements++;
        }
        Check(improvements > 0, "Missing a strict mean improvement witness.");
    }

    [Test]
    public void AdaptiveSelectionHonorsCancellation()
    {
        var preset = new Preset("grid-cancel"u8, new(1, 2, 2), new(1, 2, 0), new(1, 2, 0));
        var analysis = new ReferenceInference(preset).Analyze(
            State(preset, Cells.Rectangle(0, 0, 2, 4))
        );
        try
        {
            GridRolloutPolicy.SelectHit(preset, analysis, new CancellationToken(true));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        throw new InvalidOperationException("Cancelled adaptive grid continued.");
    }

    private static void CheckPosterior(PublicState state, Placement[][] worlds)
    {
        var analysis = new ReferenceInference(state.Preset).Analyze(state);
        Equal(worlds.Length, (int)analysis.Total);
        for (int cell = 0; cell < Cells.Count; cell++)
            Equal(Hits(worlds, cell), (int)analysis.Hits[cell]);
        int expected = OracleSelect(state.Preset, worlds, state.Unknown);
        Equal(expected, GridRolloutPolicy.SelectHit(state.Preset, analysis));
        Equal(expected, Reference(state, StrategyId.G10));
    }

    private static async Task CheckRuntime(PublicState state, PolicyEvaluator runtime)
    {
        var plan = Policy.Prepare(state, PolicyMemory.Create(StrategyId.G10, state.Generation));
        var actual = await runtime.EvaluateAsync(plan).WaitAsync(TimeSpan.FromSeconds(10));
        Equal(Reference(state, StrategyId.G10), actual.Cell);
    }

    private static int Misses(PublicState initial, Placement[] world, StrategyId strategy)
    {
        var state = initial;
        int misses = 0;
        while (!state.IsComplete)
        {
            int cell = Reference(state, strategy);
            Placement? hit = null;
            foreach (var item in world)
                if ((item.Mask & (1UL << cell)) != 0)
                    hit = item;
            if (hit is null)
                misses++;
            state = state.Observe(cell, hit).RecoverAll();
        }
        ulong occupied = world.Aggregate(0UL, (mask, p) => mask | p.Mask);
        Check(
            misses
                <= BitOperations.PopCount(
                    ReferencePolicyEvaluator.GridFor(initial.Preset) & initial.Unknown & ~occupied
                ),
            "Adaptive search exceeded the fixed-mesh miss bound."
        );
        return misses;
    }

    private static int Reference(PublicState state, StrategyId strategy)
    {
        var plan = Policy.PrepareReference(state, PolicyMemory.Create(strategy, state.Generation));
        return new ReferencePolicyEvaluator(state.Preset).Evaluate(plan).Cell;
    }

    private static int OracleSelect(Preset preset, Placement[][] worlds, ulong unknown) =>
        Enumerable
            .Range(0, Cells.Count)
            .Where(c => ((ReferencePolicyEvaluator.GridFor(preset) & unknown) & (1UL << c)) != 0)
            .Where(c => Hits(worlds, c) > 0)
            .OrderByDescending(c => Hits(worlds, c))
            .ThenBy(c => c)
            .First();

    private static int Hits(Placement[][] worlds, int cell) =>
        worlds.Count(w => w.Any(p => (p.Mask & (1UL << cell)) != 0));

    private static PublicState State(Preset preset, ulong region) =>
        new(preset, Cells.All & ~region);

    private static Placement[][] Worlds(Preset preset, ulong region)
    {
        var candidates = preset
            .Kinds.ToArray()
            .Select(
                (kind, index) =>
                    Cells
                        .Placements(kind.Height, kind.Width)
                        .ToArray()
                        .Where(mask => (mask & region) == mask)
                        .Select(mask => new Placement(index, mask))
                        .ToArray()
            )
            .ToArray();
        var worlds = new List<Placement[]>();
        var selected = new List<Placement>();
        Add(0, 0, 0, 0);
        Check(worlds.Count <= 200, "Tiny oracle fixture exceeded its fixed bound.");
        return worlds.ToArray();

        void Add(int kind, int count, int start, ulong occupied)
        {
            if (kind == 3)
            {
                worlds.Add(selected.ToArray());
                return;
            }
            if (count == preset.Kinds[kind].Count)
            {
                Add(kind + 1, 0, 0, occupied);
                return;
            }
            for (int i = start; i < candidates[kind].Length; i++)
            {
                var candidate = candidates[kind][i];
                if ((candidate.Mask & occupied) != 0)
                    continue;
                selected.Add(candidate);
                Add(kind, count + 1, i + 1, occupied | candidate.Mask);
                selected.RemoveAt(selected.Count - 1);
            }
        }
    }

    private static ObservationBroker Broker() =>
        new(
            new ObservationKernel(),
            NullLogger<ObservationBroker>.Instance,
            TimeProvider.System,
            new()
            {
                Workers = 1,
                MaxSubscribers = 1,
                CacheBytes = 0,
            }
        );

    private static void Equal(int expected, int actual) =>
        Check(expected == actual, $"Expected {expected}, got {actual}.");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
