using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class PolicyOracleTests
{
    [Test]
    public void LookaheadAndFirstDiscoveryKeepTypedWorldPartitions()
    {
        var preset = new Preset("typed-cache"u8, new(1, 2, 1), new(1, 2, 1), new(1, 1, 0));
        ulong region = Rectangle(2, 3);
        var allWorlds = Worlds(preset, region);
        foreach (int miss in new[] { -1, 0, 1, 2, 9, 10, 11 })
        {
            var worlds = miss < 0 ? allWorlds : Miss(allWorlds, miss);
            if (worlds.Length == 0)
                continue;
            var state = new PublicState(
                preset,
                (Cells.All & ~region) | (miss < 0 ? 0 : 1UL << miss)
            );
            int[] eligible = Enumerable.Range(0, 45).Where(c => Hits(worlds, c) > 0).ToArray();
            foreach (var strategy in new[] { StrategyId.L06, StrategyId.L08 })
            {
                int Score(int cell)
                {
                    int bestSum = 0;
                    foreach (
                        var group in worlds.GroupBy(w =>
                            w.FirstOrDefault(p => (p.Mask & (1UL << cell)) != 0)
                        )
                    )
                    {
                        if (group.Key.Mask == 0 && strategy == StrategyId.L06)
                            continue;
                        var children = group
                            .Select(w => w.Where(p => p != group.Key).ToArray())
                            .ToArray();
                        bestSum += Enumerable
                            .Range(0, 45)
                            .Where(c => c != cell)
                            .Max(c => Hits(children, c));
                    }
                    return strategy == StrategyId.L06
                        ? -bestSum
                        : 2 * worlds.Length - Hits(worlds, cell) - bestSum;
                }
                int expected = eligible
                    .OrderBy(Score)
                    .ThenByDescending(c => Hits(worlds, c))
                    .ThenBy(c => c)
                    .First();
                Check(
                    Select(state, strategy).Cell == expected,
                    "Typed lookahead differs from independent world partitions."
                );
            }
            int[] original = OriginalOrder(worlds);
            int minimum = Alternatives(worlds, original)
                .Append(original)
                .Min(order => OrderCost(worlds, order));
            var actual = Select(state, StrategyId.L15);
            Check(
                OrderCost(worlds, ((L15PolicyMemory)actual.Draft).Order.ToArray()) == minimum,
                "Typed L15 plan differs from independent per-world costs."
            );
        }
    }

    [Test]
    public void P01ChoicesMatchPerWorldOriginalContinuationSimulation()
    {
        int fallback = 0,
            unequalCosts = 0;
        foreach (
            var kinds in new[]
            {
                new[] { new ItemKind(1, 2, 2), new ItemKind(1, 1, 0), new ItemKind(1, 1, 0) },
                new[] { new ItemKind(1, 2, 1), new ItemKind(1, 3, 1), new ItemKind(1, 1, 0) },
            }
        )
        foreach (ulong region in Regions())
        {
            var preset = new Preset("p01-oracle"u8, kinds);
            var worlds = Worlds(preset, region);
            if (worlds.Length == 0)
                continue;
            int maximum = Enumerable.Range(0, 45).Max(c => Hits(worlds, c));
            int[] top = Enumerable.Range(0, 45).Where(c => Hits(worlds, c) == maximum).ToArray();
            if (top.Length > 1 && !SymmetricOrbit(worlds, top))
            {
                fallback++;
                var costs = top.Select(c =>
                        worlds.Sum(actual => Simulate(worlds, actual, c, false))
                    )
                    .ToArray();
                if (costs.Distinct().Count() > 1)
                {
                    unequalCosts++;
                }
            }
            var state = new PublicState(preset, Cells.All & ~region);
            Check(
                Select(state, StrategyId.P01).Cell == P01(worlds),
                "P01 differs from per-world original-continuation costs."
            );
            if (kinds[0].Count == 2 && region == (Rectangle(2, 4) & ~2UL))
            {
                Check(
                    worlds.Length == 13 && top.SequenceEqual(new[] { 9, 11 }),
                    "Non-symmetric P01 fixture changed."
                );
                Check(
                    worlds.Sum(actual => Simulate(worlds, actual, 9, false)) == 8
                        && worlds.Sum(actual => Simulate(worlds, actual, 11, false)) == 7,
                    "Original-continuation numerators changed."
                );
                Check(
                    Select(state, StrategyId.P01).Cell == 11,
                    "P01 failed to compare every tied first action."
                );
            }
        }
        Check(
            fallback > 0 && unequalCosts > 0,
            $"Missing P01 cost-comparison fixture: fallback={fallback}, unequal={unequalCosts}."
        );
        var initialPreset = new Preset("initial"u8, new(5, 8, 1), new(1, 1, 0), new(1, 1, 0));
        var initial = new PublicState(initialPreset);
        Check(
            Select(initial, StrategyId.P01).Cell == 1,
            "Initial P01 must choose the first H maximum."
        );
        var singlePreset = new Preset(
            "unique-or-orbit"u8,
            new(1, 2, 1),
            new(1, 1, 0),
            new(1, 1, 0)
        );
        Check(
            Select(new(singlePreset, Cells.All & ~Rectangle(1, 3)), StrategyId.P01).Cell == 1,
            "Unique H maximum changed."
        );
        Check(
            Select(new(singlePreset, Cells.All & ~Rectangle(2, 2)), StrategyId.P01).Cell == 0,
            "Symmetric tied orbit changed."
        );
        var symmetricWorlds = Worlds(singlePreset, Rectangle(2, 4));
        Check(
            SymmetricOrbit(symmetricWorlds, new[] { 1, 2, 10, 11 }),
            "Expected one tied symmetry orbit."
        );
        Check(
            Select(new(singlePreset, Cells.All & ~Rectangle(2, 4)), StrategyId.P01).Cell == 1,
            "One-orbit shortcut must select the first maximum."
        );
    }

    [Test]
    public void L15PlansMatchAllInsertionCostsSimulatedForEachActualWorld()
    {
        int baselineTies = 0,
            improvements = 0,
            improvementTies = 0;
        foreach (
            var kinds in new[]
            {
                new[] { new ItemKind(1, 2, 2), new ItemKind(1, 1, 0), new ItemKind(1, 1, 0) },
                new[] { new ItemKind(1, 2, 1), new ItemKind(1, 3, 1), new ItemKind(1, 1, 0) },
            }
        )
        foreach (ulong region in Regions())
        {
            var preset = new Preset("l15-oracle"u8, kinds);
            var worlds = Worlds(preset, region);
            if (worlds.Length == 0)
                continue;
            int[] q = OriginalOrder(worlds);
            var alternatives = Alternatives(worlds, q)
                .Select(order =>
                    (
                        Order: order,
                        Cost: OrderCost(worlds, order),
                        Effective: Effective(worlds, order)
                    )
                )
                .ToArray();
            int baseline = OrderCost(worlds, q),
                minimum = alternatives.Min(a => a.Cost);
            int[] expected = q;
            if (minimum >= baseline)
                baselineTies += alternatives.Count(a =>
                    a.Cost == baseline && !a.Order.SequenceEqual(q)
                );
            else
            {
                improvements++;
                var tied = alternatives.Where(a => a.Cost == minimum).ToArray();
                improvementTies += tied.Any(a =>
                    !a.Effective.AsSpan().SequenceEqual(tied[0].Effective)
                )
                    ? 1
                    : 0;
                expected = tied.OrderByDescending(a => Hits(worlds, a.Effective[0]))
                    .ThenBy(a => a.Effective, Comparer<int[]>.Create(Lex))
                    .First()
                    .Order;
                Check(
                    worlds.Length == 44
                        && baseline == 68
                        && minimum == 66
                        && q.SequenceEqual(new[] { 10, 0, 2, 18 })
                        && expected.SequenceEqual(new[] { 11, 10, 0, 2, 18 }),
                    "L15 improvement fixture changed."
                );
            }
            var actual = Select(new(preset, Cells.All & ~region), StrategyId.L15);
            Check(
                ((L15PolicyMemory)actual.Draft).Order.SequenceEqual(expected),
                "L15 differs from exhaustive per-world insertion scores."
            );
            Check(
                OrderCost(worlds, ((L15PolicyMemory)actual.Draft).Order.ToArray())
                    == Math.Min(baseline, minimum),
                "L15 did not minimize the complete plan cost."
            );
        }
        Check(baselineTies > 0, "Fixtures failed to exercise baseline-equal alternative plans.");
        Check(
            improvements > 0 && improvementTies > 0,
            $"Missing L15 improvement fixture: improvements={improvements}, ties={improvementTies}, baseline ties={baselineTies}."
        );
    }

    private static PolicyProposal Select(PublicState state, StrategyId strategy)
    {
        var plan = Policy.PrepareReference(state, PolicyMemory.Create(strategy, state.Generation));
        return Policy.Finish(plan, new ReferencePolicyEvaluator(state.Preset).Evaluate(plan));
    }

    private static int P01(Placement[][] worlds)
    {
        int highest = Enumerable.Range(0, 45).Max(c => Hits(worlds, c));
        int[] top = Enumerable.Range(0, 45).Where(c => Hits(worlds, c) == highest).ToArray();
        if (top.Length == 1 || SymmetricOrbit(worlds, top))
            return top[0];
        return top.OrderBy(c => worlds.Sum(actual => Simulate(worlds, actual, c, false)))
            .ThenBy(c => c)
            .First();
    }

    private static bool SymmetricOrbit(Placement[][] worlds, int[] top)
    {
        ulong support = worlds.SelectMany(w => w).Aggregate(0UL, (mask, p) => mask | p.Mask);
        int[] cells = Enumerable.Range(0, 45).Where(c => (support & (1UL << c)) != 0).ToArray();
        int r0 = cells.Min(c => c / 9),
            r1 = cells.Max(c => c / 9);
        int c0 = cells.Min(c => c % 9),
            c1 = cells.Max(c => c % 9);
        Placement[] Key(IEnumerable<Placement> world) =>
            world.OrderBy(p => p.Kind).ThenBy(p => p.Mask).ToArray();
        var keys = worlds.Select(Key).ToArray();
        var reachable = new HashSet<int> { top[0] };
        for (int transform = 0; transform < (r1 - r0 == c1 - c0 ? 8 : 4); transform++)
        {
            int MapCell(int cell)
            {
                int r = cell / 9 - r0,
                    c = cell % 9 - c0;
                if (transform >= 4)
                    (r, c) = (c, r);
                if ((transform & 1) != 0)
                    r = r1 - r0 - r;
                if ((transform & 2) != 0)
                    c = c1 - c0 - c;
                return (r + r0) * 9 + c + c0;
            }
            ulong MapMask(ulong mask) =>
                Enumerable
                    .Range(0, 45)
                    .Where(c => (mask & (1UL << c)) != 0)
                    .Aggregate(0UL, (mapped, c) => mapped | (1UL << MapCell(c)));
            if (
                worlds.All(w =>
                {
                    var mapped = Key(w.Select(p => new Placement(p.Kind, MapMask(p.Mask))));
                    return keys.Any(key => key.AsSpan().SequenceEqual(mapped));
                })
            )
                foreach (int cell in reachable.ToArray())
                    reachable.Add(MapCell(cell));
        }
        return top.All(reachable.Contains);
    }

    // Simulate an actual world to termination, rather than summing recursive branch numerators.
    private static int Simulate(Placement[][] worlds, Placement[] actual, int? first, bool p01)
    {
        int misses = 0;
        while (actual.Length > 0)
        {
            int cell =
                first
                ?? (
                    p01
                        ? P01(worlds)
                        : Enumerable
                            .Range(0, 45)
                            .OrderByDescending(c => Hits(worlds, c))
                            .ThenBy(c => c)
                            .First()
                );
            first = null;
            var hit = actual.FirstOrDefault(p => (p.Mask & (1UL << cell)) != 0);
            if (hit.Mask == 0)
            {
                misses++;
                worlds = Miss(worlds, cell);
            }
            else
            {
                worlds = worlds
                    .Where(w => w.Contains(hit))
                    .Select(w => w.Where(p => p != hit).ToArray())
                    .ToArray();
                actual = actual.Where(p => p != hit).ToArray();
            }
        }
        return misses;
    }

    private static int[] OriginalOrder(Placement[][] worlds)
    {
        var q = new List<int>();
        while (worlds.Length > 0)
        {
            int cell = P01(worlds);
            q.Add(cell);
            worlds = Miss(worlds, cell);
        }
        return q.ToArray();
    }

    private static IEnumerable<int[]> Alternatives(Placement[][] worlds, int[] q)
    {
        foreach (int cell in Enumerable.Range(0, 45).Where(c => Hits(worlds, c) > 0))
            for (int position = 0; position < q.Length; position++)
            {
                int old = Array.IndexOf(q, cell);
                if (old >= 0 && old < position)
                    continue;
                var list = q.ToList();
                list.Remove(cell);
                list.Insert(position, cell);
                yield return list.ToArray();
            }
    }

    private static int OrderCost(Placement[][] worlds, int[] order)
    {
        int total = 0;
        foreach (var actual in worlds)
        {
            var possible = worlds;
            bool found = false;
            foreach (int cell in order)
            {
                if (Hits(possible, cell) == 0)
                    continue;
                var hit = actual.FirstOrDefault(p => (p.Mask & (1UL << cell)) != 0);
                if (hit.Mask == 0)
                {
                    total++;
                    possible = Miss(possible, cell);
                    continue;
                }
                var child = possible
                    .Where(w => w.Contains(hit))
                    .Select(w => w.Where(p => p != hit).ToArray())
                    .ToArray();
                total += Simulate(child, actual.Where(p => p != hit).ToArray(), null, true);
                found = true;
                break;
            }
            Check(found, "Plan does not guarantee a first discovery.");
        }
        return total;
    }

    private static int[] Effective(Placement[][] worlds, int[] order)
    {
        var result = new List<int>();
        foreach (int cell in order)
        {
            if (Hits(worlds, cell) == 0)
                continue;
            result.Add(cell);
            worlds = Miss(worlds, cell);
            if (worlds.Length == 0)
                break;
        }
        return result.ToArray();
    }

    private static int Hits(Placement[][] worlds, int cell) =>
        worlds.Count(w => w.Any(p => (p.Mask & (1UL << cell)) != 0));

    private static Placement[][] Miss(Placement[][] worlds, int cell) =>
        worlds.Where(w => w.All(p => (p.Mask & (1UL << cell)) == 0)).ToArray();

    private static int Lex(int[] a, int[] b)
    {
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            if (a[i] != b[i])
                return a[i].CompareTo(b[i]);
        return a.Length.CompareTo(b.Length);
    }

    private static IEnumerable<ulong> Regions()
    {
        ulong rectangle = Rectangle(2, 4);
        yield return rectangle;
        yield return Rectangle(2, 3);
        yield return rectangle & ~(1UL << 1);
        ulong square = Rectangle(3, 3);
        yield return square;
    }

    private static ulong Rectangle(int height, int width)
    {
        ulong result = 0;
        for (int r = 0; r < height; r++)
        for (int c = 0; c < width; c++)
            result |= 1UL << (r * 9 + c);
        return result;
    }

    private static Placement[][] Worlds(Preset preset, ulong region)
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
                        for (int r = 0; r + height <= 5; r++)
                        for (int c = 0; c + width <= 9; c++)
                        {
                            ulong mask = Rectangle(height, width) << (r * 9 + c);
                            if ((mask & region) == mask)
                                masks.Add(mask);
                        }
                    return masks.Select(mask => new Placement(index, mask)).ToArray();
                }
            )
            .ToArray();
        var result = new List<Placement[]>();
        var chosen = new List<Placement>();
        Add(0, 0, 0, 0);
        Check(result.Count <= 50, "Oracle fixture is too large.");
        return result.ToArray();

        void Add(int kind, int count, int start, ulong occupied)
        {
            if (kind == 3)
            {
                result.Add(chosen.ToArray());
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
                if ((occupied & candidate.Mask) != 0)
                    continue;
                chosen.Add(candidate);
                Add(kind, count + 1, i + 1, occupied | candidate.Mask);
                chosen.RemoveAt(chosen.Count - 1);
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
