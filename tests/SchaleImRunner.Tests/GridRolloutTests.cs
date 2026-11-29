using System.Numerics;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class GridRolloutTests
{
    [Test]
    public void SmallRegionsMatchIndependentOracleAndNeverIncreaseExpectedMisses()
    {
        foreach (var shape in new[] { (1, 2), (1, 3), (2, 2) })
        {
            var preset = Single(shape.Item1, shape.Item2);
            ulong region = Cells.Rectangle(1, 1, 3, 4);
            Check(preset, region);
            Check(preset, region & ~(1UL << 21));
            Check(preset, region | Cells.Rectangle(0, 7, 2, 2));
        }
        // Exhaust every empty/unknown pattern of a six-cell region, not sampled boards.
        int[] cells = Indices(Cells.Rectangle(1, 1, 2, 3));
        for (int subset = 1; subset < 1 << cells.Length; subset++)
        {
            ulong unknown = 0;
            for (int i = 0; i < cells.Length; i++)
                if ((subset & (1 << i)) != 0)
                    unknown |= 1UL << cells[i];
            var preset = Single(1, 2);
            if (Placements(preset, unknown).Length != 0)
                Check(preset, unknown);
        }
    }

    [Test]
    public void IsolatedEdgeAndThreeLeafStarStrictlyImproveThreeMissesToOne()
    {
        var preset = Single(1, 2);
        ulong unknown = Bit(1, 1) | Bit(1, 2) | Bit(3, 5) | Bit(4, 4) | Bit(4, 5) | Bit(4, 6);
        ulong[] placements = Placements(preset, unknown);
        Equal(4, placements.Length);
        Equal(1, OracleSelect(Grid(preset), placements, false));
        Equal(31, Select(preset, unknown));
        Equal(3, SumMisses(preset, placements, false));
        Equal(1, SumMisses(preset, placements, true));
        Check(preset, unknown);
    }

    [Test]
    public void FullBoardSingleDominoStrictlyImprovesExpectedMisses()
    {
        var preset = Single(1, 2);
        ulong[] placements = Placements(preset, Cells.All);
        Equal(76, placements.Length);
        Equal(OracleSelect(Grid(preset), placements, true), Select(preset, Cells.All));
        int baseline = SumMisses(preset, placements, false);
        int improved = SumMisses(preset, placements, true);
        Equal(798, baseline);
        Equal(738, improved);
    }

    [Test]
    public void DominatedMeshAnchorUsesOffGridReplacementAndTiesUseFirstAnchor()
    {
        var preset = Single(1, 2);
        // Odd checkerboard endpoints are dominated by the even middle cell.
        ulong path = Bit(1, 2) | Bit(1, 3) | Bit(1, 4);
        Equal(2, Select(preset, path));
        // Two disconnected, equiprobable edges have equal rollout costs.
        ulong edges = Bit(1, 1) | Bit(1, 2) | Bit(4, 5) | Bit(4, 6);
        Equal(1, Select(preset, edges));
        Check(preset, path);
        Check(preset, edges);
    }

    [Test]
    public void ZeroCountKindsRetainLegacyMeshSelectionAndCancellationIsObserved()
    {
        var preset = new Preset("grid-zero-count"u8, new(2, 2, 1), new(1, 2, 0), new(2, 2, 0));
        Equal(22, BitOperations.PopCount(ReferencePolicyEvaluator.GridFor(preset)));
        var analysis = new ReferenceInference(preset).Analyze(new PublicState(preset));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            GridRolloutPolicy.Select(preset, analysis, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        throw new InvalidOperationException("Cancelled grid rollout continued.");
    }

    private static void Check(Preset preset, ulong unknown)
    {
        ulong[] placements = Placements(preset, unknown);
        Equal(OracleSelect(Grid(preset), placements, true), Select(preset, unknown));
        var state = new PublicState(preset, Cells.All & ~unknown);
        int reference = new ReferencePolicyEvaluator(preset)
            .Evaluate(
                Policy.PrepareReference(
                    state,
                    PolicyMemory.Create(StrategyId.G10, state.Generation)
                )
            )
            .Cell;
        Equal(reference, Select(preset, unknown));
        int baseline = SumMisses(preset, placements, false);
        int improved = SumMisses(preset, placements, true);
        if (improved > baseline)
            throw new InvalidOperationException("Rollout increased expected misses.");
    }

    private static int SumMisses(Preset preset, ulong[] placements, bool rollout)
    {
        int total = 0;
        ulong grid = Grid(preset);
        var selectedByUnknown = new Dictionary<ulong, int>();
        foreach (ulong truth in placements)
        {
            ulong[] remaining = placements;
            int misses = 0;
            while (true)
            {
                ulong unknown = remaining.Aggregate(0UL, (mask, p) => mask | p);
                if (!selectedByUnknown.TryGetValue(unknown, out int selected))
                {
                    selected = rollout
                        ? Select(preset, unknown)
                        : OracleSelect(grid, remaining, false);
                    selectedByUnknown.Add(unknown, selected);
                }
                if ((truth & (1UL << selected)) != 0)
                    break;
                misses++;
                remaining = remaining.Where(p => (p & (1UL << selected)) == 0).ToArray();
            }
            if (misses > BitOperations.PopCount(grid & ~truth))
                throw new InvalidOperationException("Fixed mesh cost bound was exceeded.");
            total += misses;
        }
        return total;
    }

    private static int Select(Preset preset, ulong unknown)
    {
        var state = new PublicState(preset, Cells.All & ~unknown);
        var analysis = new ReferenceInference(preset).Analyze(state);
        return GridRolloutPolicy.Select(preset, analysis);
    }

    private static int OracleSelect(ulong grid, ulong[] placements, bool rollout)
    {
        ulong support = placements.Aggregate(0UL, (mask, p) => mask | p);
        int best = -1,
            score = int.MaxValue;
        foreach (int anchor in Cells.Indices(grid & support))
        {
            int selected = Resolve(anchor, support, placements);
            if (!rollout)
                return selected;
            int misses = 0;
            foreach (ulong truth in placements)
            {
                if ((truth & (1UL << selected)) != 0)
                    continue;
                misses++;
                ulong[] remaining = placements.Where(p => (p & (1UL << selected)) == 0).ToArray();
                while (true)
                {
                    int next = OracleSelect(grid, remaining, false);
                    if ((truth & (1UL << next)) != 0)
                        break;
                    misses++;
                    remaining = remaining.Where(p => (p & (1UL << next)) == 0).ToArray();
                }
            }
            if (misses < score)
                (best, score) = (selected, misses);
        }
        return best;
    }

    private static int Resolve(int anchor, ulong support, ulong[] placements)
    {
        bool Dominates(int a, int b) =>
            placements.All(p => (p & (1UL << a)) == 0 || (p & (1UL << b)) != 0)
            && placements.Any(p => (p & (1UL << a)) == 0 && (p & (1UL << b)) != 0);
        int[] eligible = Indices(support)
            .Where(a => !Indices(support).Any(b => Dominates(a, b)))
            .ToArray();
        return eligible.Contains(anchor) ? anchor : eligible.First(b => Dominates(anchor, b));
    }

    private static ulong[] Placements(Preset preset, ulong unknown) =>
        Cells
            .Placements(preset.Kinds[0].Height, preset.Kinds[0].Width)
            .ToArray()
            .Where(p => (p & unknown) == p)
            .ToArray();

    private static Preset Single(int height, int width) =>
        new("grid-oracle"u8, new(height, width, 1), new(height, width, 0), new(height, width, 0));

    private static ulong Grid(Preset preset)
    {
        bool eight = true,
            fifteen = true;
        foreach (var kind in preset.Kinds)
        {
            eight &= kind.Height >= 2 && kind.Width >= 2;
            fifteen &= kind.Height + kind.Width - 1 >= 3;
        }
        ulong grid = 0;
        for (int r = 1; r <= 5; r++)
        for (int c = 1; c <= 9; c++)
            if (
                eight ? r % 2 == 0 && c % 2 == 0
                : fifteen ? (c - r - 1) % 3 == 0
                : (r + c) % 2 == 1
            )
                grid |= Bit(r, c);
        return grid;
    }

    private static ulong Bit(int row, int column) => 1UL << ((row - 1) * 9 + column - 1);

    private static int[] Indices(ulong mask) =>
        Enumerable.Range(0, Cells.Count).Where(cell => (mask & (1UL << cell)) != 0).ToArray();

    private static void Equal(int expected, int actual)
    {
        if (expected != actual)
            throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
