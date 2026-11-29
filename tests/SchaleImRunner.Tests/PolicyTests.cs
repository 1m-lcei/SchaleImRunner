using System.Collections.Immutable;
using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class PolicyTests
{
    [Test]
    public void EventsShareRetainedOrdersWithoutChangingEarlierMemory()
    {
        var preset = new Preset("shared-order"u8, new(1, 1, 2), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~7UL);
        var memory = new L15PolicyMemory(state.Generation, [0, 1, 2]);
        var plan = Policy.Prepare(state, memory);
        var proposal = Policy.Finish(plan, new(plan, 0, 7, memory));
        var observation = new Observation(state, 0, null);
        var next = Policy.Apply(memory, proposal, observation);
        var value = RunEvents.Opened(
            new(0, 0, StrategyId.L15), Guid.NewGuid(), proposal, observation, next
        );
        Check(value.DraftOrder == memory.Order, "The event copied an immutable retained order.");
        Check(
            memory.Cursor == 0 && ((L15PolicyMemory)next).Cursor == 1,
            "An update changed prior memory."
        );
        Check(value.DraftCursor == 0, "The event retained a mutable cursor.");
        byte[] encoded = RunEvents.Encode(value);
        Check(
            RunEvents.Encode(RunEvents.Decode(encoded)).SequenceEqual(encoded),
            "Shared order changed event bytes."
        );
    }

    [Test]
    public void FinishRejectsDraftsThatChangePhaseOrMemoryProvenance()
    {
        var preset = new Preset("draft-validation"u8, new(1, 1, 2), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 1, 4));
        var l06 = new L06PolicyMemory(state.Generation);
        var phasePlan = Policy.PrepareReference(state, l06);
        Reject(() =>
            Policy.Finish(
                phasePlan,
                new(phasePlan, 0, 15, new L06PolicyMemory(state.Generation, true))
            )
        );
        var l15 = new L15PolicyMemory(state.Generation);
        var plan = Policy.PrepareReference(state, l15);
        RejectDraft(l15 with { Generation = state.Generation + 1 });
        RejectDraft(l15 with { BoundState = state.Observe(1, null) });
        RejectDraft(PolicyMemory.Create(StrategyId.P01, state.Generation));
        RejectDraft(l15.WithPlan([0, 0]));
        RejectDraft(l15.WithPlan([0, 1], -1));
        var valid = l15.WithPlan([0, 1]);
        Check(
            ReferenceEquals(Policy.Finish(plan, new(plan, 0, 15, valid)).Draft, valid),
            "Finish replaced a valid typed draft."
        );
        Check(
            ReferenceEquals(Policy.Finish(phasePlan, new(phasePlan, 0, 15)).Draft, l06),
            "Default evaluation changed phase memory."
        );

        void RejectDraft(PolicyMemory draft) =>
            Reject(() => Policy.Finish(plan, new(plan, 0, 15, draft)));
    }

    [Test]
    public async Task FactoryBindsEachMemoryToItsStrategyAcrossGenerationCopies()
    {
        foreach (var strategy in Enum.GetValues<StrategyId>())
        {
            var memory = PolicyMemory.Create(strategy, 3);
            var copy = memory with { Generation = 4 };
            await Assert.That(copy.Strategy).IsEqualTo(strategy);
            await Assert.That(copy.GetType()).IsEqualTo(memory.GetType());
            await Assert.That(memory.Generation).IsEqualTo(3);
            await Assert.That(copy.Generation).IsEqualTo(4);
        }
        await Assert.That(PolicyMemory.Create(StrategyId.L06) is L06PolicyMemory).IsTrue();
        await Assert.That(PolicyMemory.Create(StrategyId.L15) is L15PolicyMemory).IsTrue();
        await Assert
            .That(() => PolicyMemory.Create((StrategyId)int.MaxValue))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public void PolicyMemoryOwnsExternalOrderAndKeepsOtherCopiesUnchanged()
    {
        int[] source = [1, 2, 3];
        var memory = new L15PolicyMemory(order: source);
        var retained = memory.WithCursor(1);
        source[0] = 44;
        Check(
            ((L15PolicyMemory)memory).Order.SequenceEqual(new[] { 1, 2, 3 }),
            "Constructor retained external order."
        );
        int[] replacement = [4, 5];
        var changed = memory.WithPlan(replacement);
        replacement[0] = 44;
        Check(changed.Order.SequenceEqual(new[] { 4, 5 }), "Initializer retained external order.");
        Check(
            retained.Order == ((L15PolicyMemory)memory).Order,
            "Retained memory copied its owned order."
        );
        Check(
            ((L15PolicyMemory)memory).Order.SequenceEqual(new[] { 1, 2, 3 }),
            "Another memory changed the original order."
        );
        var preset = new Preset("order-validation"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        Reject(() => Policy.PrepareReference(state, new L15PolicyMemory(order: [1, 1])));
        Reject(() => Policy.PrepareReference(state, new L15PolicyMemory(order: [-1])));
        Reject(() => Policy.PrepareReference(state, new L15PolicyMemory(order: [Cells.Count])));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [Test]
    public void LifecycleIsPureAndRejectsMismatchedCompletions()
    {
        var preset = new Preset(
            "tiny"u8,
            new ItemKind(1, 2, 3),
            new ItemKind(1, 3, 0),
            new ItemKind(2, 2, 0)
        );
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 4));
        var memory = PolicyMemory.Create(StrategyId.L06, state.Generation);
        var evaluator = new ReferencePolicyEvaluator(preset);
        PolicyPlan plan = Policy.PrepareReference(state, memory);
        var result = evaluator.Evaluate(plan);
        var proposal = Policy.Finish(plan, result);
        Check(
            evaluator.Evaluate(plan).Cell == proposal.Cell
                && ((L06PolicyMemory)memory).SecondDiscovery == false,
            "Repeated evaluation changed memory."
        );
        Reject(() => Policy.Finish(Policy.PrepareReference(state, memory), result));
        Reject(() =>
            Policy.PrepareReference(state, new L15PolicyMemory(state.Generation, order: [0, 0]))
        );
        Reject(() =>
            Policy.PrepareReference(state, new L15PolicyMemory(state.Generation, cursor: -1))
        );
        Reject(() =>
            Policy.PrepareReference(state, memory with { Generation = state.Generation + 1 })
        );
        var placement = Dominoes().First(p => (p.Mask & (1UL << proposal.Cell)) != 0);
        var observation = new Observation(state, proposal.Cell, placement);
        var after = Policy.Apply(memory, proposal, observation);
        Check(
            ((L06PolicyMemory)after).SecondDiscovery && !((L06PolicyMemory)memory).SecondDiscovery,
            "First discovery did not enter stage two."
        );
        var otherPlacement = Dominoes()
            .First(p => p != placement && (p.Mask & (1UL << proposal.Cell)) != 0);
        var wrongHistory = new PublicState(preset, observation.After.Opened, [otherPlacement]);
        Check(
            wrongHistory.Generation == after.Generation,
            "Binding fixture must have the same generation."
        );
        Reject(() => Policy.PrepareReference(wrongHistory, after));
        Reject(() => Policy.Apply(after, proposal, observation));
        var recoverPlan = Policy.PrepareReference(observation.After, after);
        var recover = Policy.Finish(recoverPlan, evaluator.Evaluate(recoverPlan));
        var recovered = new Observation(observation.After, recover.Cell, placement);
        var afterRecovery = Policy.Apply(after, recover, recovered);
        Check(
            ((L06PolicyMemory)afterRecovery).SecondDiscovery,
            "Recovery counted as a second discovery."
        );
        var nextState = recovered.After;
        var nextPlan = Policy.PrepareReference(nextState, afterRecovery);
        var next = Policy.Finish(nextPlan, evaluator.Evaluate(nextPlan));
        var second = Dominoes()
            .First(p => (p.Mask & (1UL << next.Cell)) != 0 && (p.Mask & nextState.Revealed) == 0);
        var afterSecond = Policy.Apply(afterRecovery, next, new(nextState, next.Cell, second));
        Check(
            !((L06PolicyMemory)afterSecond).SecondDiscovery,
            "Second discovery did not return to stage one."
        );
    }

    [Test]
    public void EveryTinyWorldMatchesIndependentProbabilityAndCoverChoices()
    {
        foreach (int count in new[] { 1, 2, 3, 4 })
        {
            var preset = new Preset(
                "tiny"u8,
                new ItemKind(1, 2, count),
                new ItemKind(1, 3, 0),
                new ItemKind(2, 2, 0)
            );
            var root = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 4));
            Placement[][] worlds = Worlds(count);
            foreach (var strategy in Enum.GetValues<StrategyId>())
            {
                var evaluator = new ReferencePolicyEvaluator(preset);
                foreach (Placement[] world in worlds)
                {
                    var state = root;
                    var memory = PolicyMemory.Create(strategy, state.Generation);
                    while (!state.IsComplete)
                    {
                        var plan = Policy.PrepareReference(state, memory);
                        var proposal = Policy.Finish(plan, evaluator.Evaluate(plan));
                        if (state.KnownUnopened == 0)
                        {
                            var possible = Compatible(worlds, state);
                            var candidates = possible
                                .SelectMany(w => w)
                                .Where(p => !state.Discovered.Contains(p))
                                .Distinct()
                                .ToArray();
                            var hits = Enumerable
                                .Range(0, 45)
                                .Select(c =>
                                    possible.Count(w =>
                                        w.Any(p =>
                                            !state.Discovered.Contains(p)
                                            && (p.Mask & (1UL << c)) != 0
                                        )
                                    )
                                )
                                .ToArray();
                            var eligible = Enumerable
                                .Range(0, 45)
                                .Where(c => hits[c] > 0)
                                .ToArray();
                            if (state.RemainingCount == 1)
                                eligible = eligible
                                    .Where(a =>
                                        !eligible.Any(b =>
                                            candidates.All(p =>
                                                (p.Mask & (1UL << a)) == 0
                                                || (p.Mask & (1UL << b)) != 0
                                            )
                                            && candidates.Any(p =>
                                                (p.Mask & (1UL << a)) == 0
                                                && (p.Mask & (1UL << b)) != 0
                                            )
                                        )
                                    )
                                    .ToArray();
                            Check(
                                proposal.G == eligible.Aggregate(0UL, (m, c) => m | (1UL << c)),
                                "G differs from independent worlds."
                            );
                            if (
                                strategy == StrategyId.P01
                                || strategy == StrategyId.H11 && state.RemainingCount <= 3
                                || strategy == StrategyId.L06
                                    && (
                                        ((L06PolicyMemory)memory).SecondDiscovery
                                        || state.RemainingCount == 1
                                    )
                                || strategy == StrategyId.L08 && state.RemainingCount == 1
                                || strategy == StrategyId.L15 && state.RemainingCount != 2
                            )
                            {
                                var remainingWorlds = possible
                                    .Select(w =>
                                        w.Where(p => !state.Discovered.Contains(p)).ToArray()
                                    )
                                    .ToArray();
                                Check(
                                    proposal.Cell == P01(remainingWorlds),
                                    $"P01 differs: strategy={strategy} O={state.Opened} D={string.Join(';', state.Discovered.ToArray())} actual={proposal.Cell} expected={P01(remainingWorlds)}."
                                );
                            }
                            if (
                                strategy == StrategyId.L15
                                && state.RemainingCount == 2
                                && ((L15PolicyMemory)memory).Order.IsEmpty
                            )
                            {
                                var remainingWorlds = possible
                                    .Select(w =>
                                        w.Where(p => !state.Discovered.Contains(p)).ToArray()
                                    )
                                    .ToArray();
                                Check(
                                    ((L15PolicyMemory)proposal.Draft).Order.SequenceEqual(
                                        Plan(remainingWorlds)
                                    ),
                                    "L15 differs from exhaustive single-insertion plans."
                                );
                            }
                            if (
                                strategy == StrategyId.C06
                                || (strategy == StrategyId.H11 && state.RemainingCount >= 4)
                            )
                                Check(
                                    proposal.Cell == Cover(eligible, candidates),
                                    "Unweighted minimum cover differs."
                                );
                            if (
                                strategy == StrategyId.L06
                                    && !((L06PolicyMemory)memory).SecondDiscovery
                                    && state.RemainingCount > 1
                                || strategy == StrategyId.L08 && state.RemainingCount > 1
                            )
                            {
                                int Score(int cell)
                                {
                                    int bestSum = 0;
                                    foreach (
                                        var group in possible.GroupBy(w =>
                                            w.FirstOrDefault(p =>
                                                !state.Discovered.Contains(p)
                                                && (p.Mask & (1UL << cell)) != 0
                                            )
                                        )
                                    )
                                    {
                                        if (group.Key.Mask == 0 && strategy == StrategyId.L06)
                                            continue;
                                        var children = group
                                            .Select(w =>
                                                w.Where(p =>
                                                        !state.Discovered.Contains(p)
                                                        && p != group.Key
                                                    )
                                                    .ToArray()
                                            )
                                            .ToArray();
                                        bestSum += Enumerable
                                            .Range(0, 45)
                                            .Max(c =>
                                                c == cell
                                                    ? 0
                                                    : children.Count(w =>
                                                        w.Any(p => (p.Mask & (1UL << c)) != 0)
                                                    )
                                            );
                                    }
                                    return strategy == StrategyId.L06
                                        ? bestSum
                                        : 2 * possible.Length - hits[cell] - bestSum;
                                }
                                int expected =
                                    strategy == StrategyId.L06
                                        ? eligible
                                            .OrderByDescending(Score)
                                            .ThenByDescending(c => hits[c])
                                            .ThenBy(c => c)
                                            .First()
                                        : eligible
                                            .OrderBy(Score)
                                            .ThenByDescending(c => hits[c])
                                            .ThenBy(c => c)
                                            .First();
                                Check(
                                    proposal.Cell == expected,
                                    "Two-step score differs from independent world partitions."
                                );
                            }
                        }
                        Placement? item = world
                            .Where(p => (p.Mask & (1UL << proposal.Cell)) != 0)
                            .Select(p => (Placement?)p)
                            .FirstOrDefault();
                        var observation = new Observation(state, proposal.Cell, item);
                        memory = Policy.Apply(memory, proposal, observation);
                        state = observation.After;
                    }
                    Check(
                        state.Opened == (state.Opened | state.Revealed),
                        "Terminal recovery incomplete."
                    );
                }
            }
        }
    }

    [Test]
    public void L15RetainsOrderAfterMissAndSkipsZeroHitWithoutOpening()
    {
        var preset = new Preset(
            "tiny"u8,
            new ItemKind(1, 2, 2),
            new ItemKind(1, 3, 0),
            new ItemKind(2, 2, 0)
        );
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 4));
        var evaluator = new ReferencePolicyEvaluator(preset);
        var memory = PolicyMemory.Create(StrategyId.L15, state.Generation);
        var plan = Policy.PrepareReference(state, memory);
        var first = Policy.Finish(plan, evaluator.Evaluate(plan));
        Check(!((L15PolicyMemory)first.Draft).Order.IsEmpty, "L15 failed to produce a plan.");
        var miss = new Observation(state, first.Cell, null);
        memory = Policy.Apply(memory, first, miss);
        var secondPlan = Policy.PrepareReference(miss.After, memory);
        var second = Policy.Finish(secondPlan, evaluator.Evaluate(secondPlan));
        Check(
            ((L15PolicyMemory)second.Draft).Order == ((L15PolicyMemory)first.Draft).Order
                && ((L15PolicyMemory)second.Draft).Cursor > ((L15PolicyMemory)first.Draft).Cursor,
            "Miss replanned the retained order."
        );

        var line = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 1, 5));
        var retained = new L15PolicyMemory(line.Generation, order: [44, 2, 0, 1, 3, 4]);
        var retainedPlan = Policy.PrepareReference(line, retained);
        var selected = Policy.Finish(retainedPlan, evaluator.Evaluate(retainedPlan));
        Check(
            selected.Cell == 2
                && ((L15PolicyMemory)selected.Draft).Cursor == 1
                && selected.Draft.Generation == line.Generation,
            "Zero-hit skip consumed an observation."
        );
    }

    private static Placement[] Dominoes()
    {
        List<Placement> placements = [];
        for (int r = 0; r < 2; r++)
        for (int c = 0; c < 4; c++)
        {
            if (c < 3)
                placements.Add(new(0, (1UL << (9 * r + c)) | (1UL << (9 * r + c + 1))));
            if (r == 0)
                placements.Add(new(0, (1UL << c) | (1UL << (9 + c))));
        }
        return placements.ToArray();
    }

    private static Placement[][] Worlds(int count)
    {
        var placements = Dominoes();
        List<Placement[]> worlds = [];
        void Add(int start, List<Placement> chosen, ulong occupied)
        {
            if (chosen.Count == count)
            {
                worlds.Add(chosen.ToArray());
                return;
            }
            for (int i = start; i < placements.Length; i++)
                if ((placements[i].Mask & occupied) == 0)
                {
                    chosen.Add(placements[i]);
                    Add(i + 1, chosen, occupied | placements[i].Mask);
                    chosen.RemoveAt(chosen.Count - 1);
                }
        }
        Add(0, [], 0);
        return worlds.ToArray();
    }

    private static Placement[][] Compatible(Placement[][] worlds, PublicState state) =>
        worlds
            .Where(w =>
                state.Discovered.ToArray().All(w.Contains)
                && w.All(p => (p.Mask & state.Empty) == 0)
            )
            .ToArray();

    private static int[] HitCounts(Placement[][] worlds) =>
        Enumerable
            .Range(0, 45)
            .Select(c => worlds.Count(w => w.Any(p => (p.Mask & (1UL << c)) != 0)))
            .ToArray();

    private static IEnumerable<Placement[][]> Children(Placement[][] worlds, int cell) =>
        worlds
            .GroupBy(w => w.FirstOrDefault(p => (p.Mask & (1UL << cell)) != 0))
            .Select(g => g.Select(w => w.Where(p => p != g.Key).ToArray()).ToArray());

    private static int GreedyCost(Placement[][] worlds)
    {
        if (worlds[0].Length == 0)
            return 0;
        int[] hits = HitCounts(worlds);
        int cell = Array.IndexOf(hits, hits.Max());
        return worlds.Length - hits[cell] + Children(worlds, cell).Sum(GreedyCost);
    }

    private static int P01(Placement[][] worlds)
    {
        int[] hits = HitCounts(worlds);
        int[] tied = Enumerable.Range(0, 45).Where(c => hits[c] == hits.Max()).ToArray();
        if (SameWorldOrbit(worlds, tied))
            return tied[0];
        return tied.OrderBy(c => worlds.Length - hits[c] + Children(worlds, c).Sum(GreedyCost))
            .ThenBy(c => c)
            .First();
    }

    private static bool SameWorldOrbit(Placement[][] worlds, int[] tied)
    {
        if (tied.Length == 1)
            return true;
        var candidates = worlds.SelectMany(w => w).Distinct().ToArray();
        var all = candidates
            .SelectMany(p => Enumerable.Range(0, 45).Where(c => (p.Mask & (1UL << c)) != 0))
            .ToHashSet();
        List<HashSet<int>> regions = [all];
        var todo = all.ToHashSet();
        while (todo.Count > 0)
        {
            var region = new HashSet<int> { todo.First() };
            int size;
            do
            {
                size = region.Count;
                foreach (var p in candidates)
                    if (region.Any(c => (p.Mask & (1UL << c)) != 0))
                        region.UnionWith(all.Where(c => (p.Mask & (1UL << c)) != 0));
            } while (size != region.Count);
            regions.Add(region);
            todo.ExceptWith(region);
        }
        static Placement[] WorldKey(IEnumerable<Placement> w) =>
            w.OrderBy(p => p.Kind).ThenBy(p => p.Mask).ToArray();
        var keys = worlds.Select(WorldKey).ToArray();
        List<int[]> maps = [];
        foreach (var region in regions)
        {
            int top = region.Min(c => c / 9),
                left = region.Min(c => c % 9);
            int h = region.Max(c => c / 9) - top + 1,
                w = region.Max(c => c % 9) - left + 1;
            for (int transpose = 0; transpose <= (h == w ? 1 : 0); transpose++)
            for (int flipR = 0; flipR < 2; flipR++)
            for (int flipC = 0; flipC < 2; flipC++)
            {
                int[] map = Enumerable.Range(0, 45).ToArray();
                for (int r = 0; r < h; r++)
                for (int c = 0; c < w; c++)
                {
                    int rr = flipR == 0 ? r : h - 1 - r,
                        cc = flipC == 0 ? c : w - 1 - c;
                    if (transpose == 1)
                        (rr, cc) = (cc, rr);
                    map[9 * (top + r) + left + c] = 9 * (top + rr) + left + cc;
                }
                if (
                    worlds.All(world =>
                    {
                        var mapped = WorldKey(
                            world.Select(p => new Placement(
                                p.Kind,
                                Enumerable
                                    .Range(0, 45)
                                    .Where(c => (p.Mask & (1UL << c)) != 0)
                                    .Aggregate(0UL, (m, c) => m | (1UL << map[c]))
                            ))
                        );
                        return keys.Any(key => key.AsSpan().SequenceEqual(mapped));
                    })
                )
                    maps.Add(map);
            }
        }
        var orbit = new HashSet<int> { tied[0] };
        int previous;
        do
        {
            previous = orbit.Count;
            foreach (var map in maps)
                orbit.UnionWith(orbit.ToArray().Select(c => map[c]));
        } while (previous != orbit.Count);
        return tied.All(orbit.Contains);
    }

    private static int LastCost(Placement[][] worlds)
    {
        int cell = P01(worlds);
        var miss = worlds.Where(w => w.All(p => (p.Mask & (1UL << cell)) == 0)).ToArray();
        return miss.Length + (miss.Length == 0 ? 0 : LastCost(miss));
    }

    private static int[] Plan(Placement[][] worlds)
    {
        var current = worlds;
        List<int> q = [];
        do
        {
            int cell = P01(current);
            q.Add(cell);
            current = current.Where(w => w.All(p => (p.Mask & (1UL << cell)) == 0)).ToArray();
        } while (current.Length > 0);
        (int Cost, int[] Effective) Score(int[] order)
        {
            current = worlds;
            int cost = 0;
            List<int> effective = [];
            foreach (int cell in order)
            {
                if (current.All(w => w.All(p => (p.Mask & (1UL << cell)) == 0)))
                    continue;
                effective.Add(cell);
                foreach (var child in Children(current, cell))
                    if (child[0].Length == 1)
                        cost += LastCost(child);
                    else
                    {
                        cost += child.Length;
                        current = child;
                    }
                if (current.All(w => w.Length == 2 && w.All(p => (p.Mask & (1UL << cell)) == 0)))
                    continue;
                break;
            }
            return (cost, effective.ToArray());
        }
        var bestOrder = q.ToArray();
        var baseline = Score(bestOrder);
        var best = baseline;
        int[] rootHits = HitCounts(worlds);
        foreach (int a in Enumerable.Range(0, 45).Where(c => rootHits[c] > 0))
            for (int i = 0; i < q.Count; i++)
            {
                int[] order = q.Take(i).Append(a).Concat(q.Skip(i).Where(c => c != a)).ToArray();
                var score = Score(order);
                int lex = score.Effective.AsSpan().SequenceCompareTo(best.Effective);
                if (
                    score.Cost < baseline.Cost
                    && (
                        score.Cost < best.Cost
                        || score.Cost == best.Cost
                            && (
                                rootHits[score.Effective[0]] > rootHits[best.Effective[0]]
                                || rootHits[score.Effective[0]] == rootHits[best.Effective[0]]
                                    && lex < 0
                            )
                    )
                )
                {
                    best = score;
                    bestOrder = order;
                }
                if (q[i] == a)
                    break;
            }
        return bestOrder;
    }

    private static int Cover(int[] eligible, Placement[] candidates)
    {
        int[]? best = null;
        for (int subset = 1; subset < (1 << eligible.Length); subset++)
        {
            int[] cells = eligible.Where((_, i) => (subset & (1 << i)) != 0).ToArray();
            if (
                best is not null && cells.Length > best.Length
                || !candidates.All(p => cells.Any(c => (p.Mask & (1UL << c)) != 0))
            )
                continue;
            if (
                best is null
                || cells.Length < best.Length
                || cells.AsSpan().SequenceCompareTo(best) < 0
            )
                best = cells;
        }
        return best!
            .OrderByDescending(c => candidates.Count(p => (p.Mask & (1UL << c)) != 0))
            .ThenBy(c => c)
            .First();
    }

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("Invalid request was accepted.");
    }
}
