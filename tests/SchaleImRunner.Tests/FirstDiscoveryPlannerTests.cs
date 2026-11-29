using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class FirstDiscoveryPlannerTests
{
    [Test]
    public async Task RejectsWrongItemCountsAndUnrecoveredItemsBeforeAnalysis()
    {
        await using var scheduler = new CpuScheduler(1);
        var planner = new FirstDiscoveryPlanner(
            scheduler,
            (_, _) => throw new InvalidOperationException("Invalid roots must not be analyzed."),
            (_, _, _) => throw new InvalidOperationException("Invalid roots must not be selected.")
        );
        var preset = new Preset(
            "first-discovery-guards"u8,
            new(1, 2, 3),
            new(1, 1, 0),
            new(1, 1, 0)
        );
        var initial = new PublicState(preset);
        var unrecovered = initial.Observe(0, new Placement(0, 3));
        var oneRemaining = unrecovered.RecoverAll().Observe(2, new Placement(0, 12)).RecoverAll();

        Check(
            unrecovered.RemainingCount == 2 && unrecovered.KnownUnopened != 0,
            "Invalid fixture."
        );
        foreach (var root in new[] { initial, unrecovered, oneRemaining })
            await Reject<ArgumentOutOfRangeException>(() => planner.PlanAsync(root));
    }

    [Test]
    public async Task AsyncPlansMatchEverySingleInsertionAndIndependentPerWorldMissCosts()
    {
        var preset = new Preset(
            "async-first-discovery"u8,
            new(1, 2, 1),
            new(1, 2, 1),
            new(1, 1, 0)
        );
        var allWorlds = Worlds();
        foreach (int workers in new[] { 1, 8 })
        {
            await using var scheduler = new CpuScheduler(workers, queueCapacity: 1);
            var p01 = new ReferencePolicyEvaluator(preset);
            int lastSelections = 0;
            var planner = new FirstDiscoveryPlanner(
                scheduler,
                (state, token) =>
                    scheduler.RunAsync(
                        (arena, cancellation) => ExactKernel.Analyze(state, arena, cancellation),
                        token
                    ),
                (state, _, token) =>
                    scheduler.RunAsync(
                        (_, cancellation) =>
                        {
                            if (state.RemainingCount == 1)
                                lastSelections++;
                            return p01.Evaluate(
                                Policy.PrepareReference(
                                    state,
                                    PolicyMemory.Create(StrategyId.P01, state.Generation)
                                ),
                                cancellation
                            ).Cell;
                        },
                        token
                    )
            );
            foreach (int empty in new[] { -1, 0, 1, 2, 9, 10, 11 })
            {
                Placement[][] worlds =
                    empty < 0
                        ? allWorlds
                        : allWorlds
                            .Where(w => w.All(p => (p.Mask & (1UL << empty)) == 0))
                            .ToArray();
                if (worlds.Length == 0)
                    continue;
                ulong opened = Cells.All & ~Cells.Rectangle(0, 0, 2, 3);
                if (empty >= 0)
                    opened |= 1UL << empty;
                var root = new PublicState(preset, opened);
                FirstDiscoveryPlan plan = await planner.PlanAsync(root);
                var compact = await new FirstDiscoveryPlanner(
                    scheduler,
                    (state, token) =>
                        scheduler.RunAsync(
                            (arena, ct) => ExactKernel.Analyze(state, arena, ct),
                            token
                        ),
                    (state, _, token) =>
                        scheduler.RunAsync(
                            (_, ct) =>
                                p01.Evaluate(
                                    Policy.PrepareReference(
                                        state,
                                        PolicyMemory.Create(StrategyId.P01, state.Generation)
                                    ),
                                    ct
                                ).Cell,
                            token
                        ),
                    lastItemCost: (state, token) =>
                        scheduler.RunAsync((_, ct) => SingleItemPolicy.Cost(state, ct), token)
                ).PlanAsync(root);
                Check(
                    compact.Order.SequenceEqual(plan.Order)
                        && compact.Cost == plan.Cost
                        && compact.BaselineCost == plan.BaselineCost
                        && compact.CandidateCount == plan.CandidateCount,
                    "Compact last-item evaluation changed L15 candidates or exact costs."
                );
                int[] q = Original(root, p01);
                var original = Score(root, worlds, q, p01);
                var best = original;
                int[] expected = q;
                int[] hits = Enumerable
                    .Range(0, 45)
                    .Select(c => worlds.Count(w => w.Any(p => (p.Mask & (1UL << c)) != 0)))
                    .ToArray();
                int alternatives = 1;
                foreach (int cell in Enumerable.Range(0, 45).Where(c => hits[c] > 0))
                    for (int position = 0; position < q.Length; position++)
                    {
                        int[] order = q.Take(position)
                            .Append(cell)
                            .Concat(q.Skip(position).Where(c => c != cell))
                            .ToArray();
                        var candidate = Score(root, worlds, order, p01);
                        alternatives++;
                        if (
                            candidate.Cost < original.Cost
                            && (
                                candidate.Cost < best.Cost
                                || candidate.Cost == best.Cost
                                    && (
                                        hits[candidate.Effective[0]] > hits[best.Effective[0]]
                                        || hits[candidate.Effective[0]] == hits[best.Effective[0]]
                                            && Lex(candidate.Effective, best.Effective) < 0
                                    )
                            )
                        )
                        {
                            best = candidate;
                            expected = order;
                        }
                        if (q[position] == cell)
                            break;
                    }
                Check(
                    plan.Order.SequenceEqual(expected),
                    "Async L15 changed the winning retained order."
                );
                Check(
                    plan.Cost == (UInt128)best.Cost && plan.BaselineCost == (UInt128)original.Cost,
                    "Async L15 numerator differs from per-world actual-P01 simulation."
                );
                Check(
                    plan.CandidateCount == alternatives,
                    "L15 omitted an advance/insertion alternative."
                );
            }
            Check(lastSelections > 0, "Residual-one P01 callback was bypassed.");
            Check(
                scheduler.Snapshot.ActiveReservedBytes == 0,
                "Async L15 retained a worker reservation."
            );
        }
    }

    [Test]
    public async Task OriginalTieIsRetainedAndFailuresDoNotReturnPlans()
    {
        var preset = new Preset("first-discovery-tie"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        var root = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 1, 4));
        await using var scheduler = new CpuScheduler(1, queueCapacity: 1);
        var reference = new ReferencePolicyEvaluator(preset);
        Task<ExactAnalysis> Analyze(PublicState state, CancellationToken token) =>
            scheduler.RunAsync(
                (arena, cancellation) => ExactKernel.Analyze(state, arena, cancellation),
                token
            );
        Task<int> Select(PublicState state, ExactAnalysis _, CancellationToken token) =>
            scheduler.RunAsync(
                (_, cancellation) =>
                    reference
                        .Evaluate(
                            Policy.PrepareReference(
                                state,
                                PolicyMemory.Create(StrategyId.P01, state.Generation)
                            ),
                            cancellation
                        )
                        .Cell,
                token
            );
        var planner = new FirstDiscoveryPlanner(scheduler, Analyze, Select);
        var result = await planner.PlanAsync(root);
        Check(
            result.Order.SequenceEqual(Original(root, reference))
                && result.Cost == 0
                && result.BaselineCost == 0,
            "An equal-cost insertion replaced original Q."
        );
        await Reject<OperationCanceledException>(() =>
            planner.PlanAsync(root, new CancellationToken(true))
        );
        await Reject<InvalidOperationException>(() =>
            new FirstDiscoveryPlanner(
                scheduler,
                Analyze,
                (_, _, _) => Task.FromResult(44)
            ).PlanAsync(root)
        );
        var recovery = root.Observe(0, new Placement(0, 3));
        await Reject<ArgumentException>(() => planner.PlanAsync(recovery));
        Check(
            (await planner.PlanAsync(root)).Cost == 0,
            "Planner could not be reused after failure."
        );
    }

    private static int[] Original(PublicState root, ReferencePolicyEvaluator p01)
    {
        var inference = new ReferenceInference(root.Preset);
        var q = new List<int>();
        var state = root;
        while (true)
        {
            var analysis = inference.Analyze(state);
            int cell = p01.Evaluate(
                Policy.PrepareReference(
                    state,
                    PolicyMemory.Create(StrategyId.P01, state.Generation)
                )
            ).Cell;
            q.Add(cell);
            if (analysis.Hits[cell] == analysis.Total)
                return q.ToArray();
            state = state.Observe(cell, null);
        }
    }

    private static (int Cost, int[] Effective) Score(
        PublicState root,
        Placement[][] worlds,
        int[] order,
        ReferencePolicyEvaluator p01
    )
    {
        var effective = new List<int>();
        var possible = worlds;
        foreach (int cell in order)
        {
            if (!possible.Any(w => w.Any(p => (p.Mask & (1UL << cell)) != 0)))
                continue;
            effective.Add(cell);
            possible = possible.Where(w => w.All(p => (p.Mask & (1UL << cell)) == 0)).ToArray();
            if (possible.Length == 0)
                break;
        }
        Check(possible.Length == 0, "Oracle order did not guarantee a discovery.");
        int cost = 0;
        foreach (Placement[] world in worlds)
        {
            PublicState state = root;
            foreach (int cell in effective)
            {
                Placement? hit = world
                    .Where(p => (p.Mask & (1UL << cell)) != 0)
                    .Select(p => (Placement?)p)
                    .FirstOrDefault();
                state = state.Observe(cell, hit).RecoverAll();
                if (hit is not null)
                    break;
                cost++;
            }
            while (state.RemainingCount > 0)
            {
                int cell = p01.Evaluate(
                    Policy.PrepareReference(
                        state,
                        PolicyMemory.Create(StrategyId.P01, state.Generation)
                    )
                ).Cell;
                Placement? hit = world
                    .Where(p => (p.Mask & (1UL << cell)) != 0)
                    .Select(p => (Placement?)p)
                    .FirstOrDefault();
                state = state.Observe(cell, hit).RecoverAll();
                if (hit is null)
                    cost++;
            }
        }
        return (cost, effective.ToArray());
    }

    private static Placement[][] Worlds()
    {
        var masks = new List<ulong>();
        for (int r = 0; r < 2; r++)
        for (int c = 0; c < 3; c++)
        {
            if (c < 2)
                masks.Add((1UL << (9 * r + c)) | (1UL << (9 * r + c + 1)));
            if (r == 0)
                masks.Add((1UL << c) | (1UL << (9 + c)));
        }
        var worlds = new List<Placement[]>();
        foreach (ulong a in masks)
        foreach (ulong b in masks)
            if ((a & b) == 0)
                worlds.Add([new(0, a), new(1, b)]);
        return worlds.ToArray();
    }

    private static int Lex(int[] left, int[] right)
    {
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
            if (left[i] != right[i])
                return left[i].CompareTo(right[i]);
        return left.Length.CompareTo(right.Length);
    }

    private static async Task Reject<T>(Func<Task<FirstDiscoveryPlan>> action)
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
