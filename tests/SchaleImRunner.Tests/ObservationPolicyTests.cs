using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class ObservationPolicyTests
{
    [Test]
    public void ApproximateToleranceIsInclusiveSequentialAndUsesExactParentHits()
    {
        foreach (var strategy in new[] { StrategyId.L06, StrategyId.L08 })
        {
            UInt128 n = 1_000_000;
            UInt128[] sequential =
                strategy == StrategyId.L06 ? [100, 91, 82] : [n + 100, n + 109, n + 118];
            Check(
                SelectSynthetic(strategy, n, sequential, [200, 210, 220], true) == 2,
                "Tolerance comparison lost its updated incumbent."
            );
            Check(
                SelectSynthetic(strategy, n, sequential, [200, 210, 220], false) == 0,
                "Exact children used approximate tolerance."
            );
            UInt128[] boundary = strategy == StrategyId.L06 ? [100, 90] : [n + 100, n + 110];
            Check(
                SelectSynthetic(strategy, n, boundary, [200, 201], true) == 1,
                "Epsilon boundary must be inclusive."
            );
            boundary[1] = strategy == StrategyId.L06 ? 89 : n + 111;
            Check(
                SelectSynthetic(strategy, n, boundary, [200, 201], true) == 0,
                "A score beyond epsilon was tied."
            );
            UInt128[] tied =
                strategy == StrategyId.L06 ? [100, 100, 100] : [n + 100, n + 100, n + 100];
            Check(
                SelectSynthetic(strategy, n, tied, [200, 201, 201], true) == 1,
                "Exact H then coordinate tie-break changed."
            );
            UInt128[] small = strategy == StrategyId.L06 ? [100, 99] : [100_100, 100_101];
            Check(
                SelectSynthetic(strategy, 99_999, small, [200, 201], true) == 0,
                "Floor(N/100000) must be zero for small N."
            );
        }
    }

    [Test]
    public void TinyExactBundlesMatchIndependentWorldPartitionsAndReferenceChoices()
    {
        var preset = new Preset(
            "tiny-observation-policy"u8,
            new(1, 2, 1),
            new(1, 1, 1),
            new(1, 1, 0)
        );
        ulong region = Cells.Rectangle(0, 0, 2, 3);
        var worlds = TinyWorlds();
        int[] regionCells = [0, 1, 2, 9, 10, 11];
        using var arena = new WorkerArena();
        var kernel = new ObservationKernel();
        var reference = new ReferencePolicyEvaluator(preset);
        for (int subset = 0; subset < 64; subset++)
        {
            ulong empty = 0;
            for (int i = 0; i < regionCells.Length; i++)
                if ((subset & (1 << i)) != 0)
                    empty |= 1UL << regionCells[i];
            var possible = worlds.Where(w => w.All(p => (p.Mask & empty) == 0)).ToArray();
            if (possible.Length == 0)
                continue;
            var state = new PublicState(preset, Cells.All & ~region | empty);
            var bundle = kernel.Evaluate(state, arena);
            Check(!bundle.WasApproximate, "Tiny child unexpectedly used FP32.");
            foreach (var strategy in new[] { StrategyId.L06, StrategyId.L08 })
            {
                var memory = PolicyMemory.Create(strategy, state.Generation);
                var plan = Policy.PrepareObservation(state, memory);
                var evaluation = ObservationPolicyEvaluator.Evaluate(plan, bundle);
                var proposal = Policy.Finish(plan, evaluation);
                int expected = IndependentChoice(possible, strategy);
                Check(
                    proposal.Cell == expected,
                    "Exact bundle choice differs from independent world partitions."
                );
                Check(
                    reference.Evaluate(Policy.PrepareReference(state, memory)).Cell == expected,
                    "Bundle and exact reference choices differ."
                );
                Check(
                    ObservationPolicyEvaluator.Evaluate(plan, bundle).Cell == proposal.Cell,
                    "Repeated evaluation mutated policy state."
                );
            }
        }
    }

    [Test]
    public void ActualFp32RowsKeepDistinctProfileAndLifecycle()
    {
        var preset = new Preset("float-policy"u8, new(1, 1, 11), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        using var arena = new WorkerArena();
        var bundle = new ObservationKernel().Evaluate(state, arena);
        Check(
            bundle.WasApproximate && bundle.Parent.Total > uint.MaxValue,
            "Fixture did not exercise actual FP32 rows."
        );
        foreach (var strategy in new[] { StrategyId.L06, StrategyId.L08 })
        {
            var memory = PolicyMemory.Create(strategy);
            var plan = Policy.PrepareObservation(state, memory);
            Check(
                plan.Mode == PolicyEvaluationMode.Observation
                    && ObservationBundle.NumericProfile.SequenceEqual("mixed-fma-v1"u8),
                "Numeric profile was mislabeled."
            );
            var proposal = Policy.Finish(plan, ObservationPolicyEvaluator.Evaluate(plan, bundle));
            Check(proposal.Cell == 0, "Symmetric FP32 fixture lost coordinate tie-break.");
            Reject(() =>
                ObservationPolicyEvaluator.Evaluate(Policy.PrepareReference(state, memory), bundle)
            );
            Reject(() => new ReferencePolicyEvaluator(preset).Evaluate(plan));
            var observation = new Observation(
                state,
                proposal.Cell,
                new Placement(0, 1UL << proposal.Cell)
            );
            var next = Policy.Apply(memory, proposal, observation);
            Check(
                next.Generation == observation.After.Generation
                    && (next is L06PolicyMemory { SecondDiscovery: true })
                        == (strategy == StrategyId.L06),
                "Mixed proposal changed lifecycle semantics."
            );
            Reject(() => Policy.Apply(next, proposal, observation));
            if (strategy == StrategyId.L06)
            {
                Reject(() => Policy.PrepareObservation(observation.After, next));
                Check(
                    Policy.PrepareReference(observation.After, next).Mode
                        == PolicyEvaluationMode.Reference,
                    "Second-stage P01 was mislabeled mixed."
                );
            }
            else
                Check(
                    Policy.PrepareObservation(observation.After, next).Mode
                        == PolicyEvaluationMode.Observation,
                    "L08 failed to replan after discovery."
                );
        }
    }

    [Test]
    public void UnsupportedPhaseAndWrongBundleAreRejected()
    {
        var preset = new Preset("phase-policy"u8, new(1, 2, 3), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 4));
        var memory = PolicyMemory.Create(StrategyId.L08, state.Generation);
        using var arena = new WorkerArena();
        var kernel = new ObservationKernel();
        var bundle = kernel.Evaluate(state, arena);
        var other = state.Observe(0, null);
        Reject(() =>
            ObservationPolicyEvaluator.Evaluate(
                Policy.PrepareObservation(other, memory with { Generation = other.Generation }),
                bundle
            )
        );
        var differentDimensions = new Preset(
            "other-dimensions"u8,
            new(1, 3, 3),
            new(1, 1, 0),
            new(1, 1, 0)
        );
        var wrong = new PublicState(differentDimensions, state.Opened);
        Reject(() =>
            ObservationPolicyEvaluator.Evaluate(
                Policy.PrepareObservation(
                    wrong,
                    PolicyMemory.Create(StrategyId.L08, wrong.Generation)
                ),
                bundle
            )
        );
        Reject(() =>
            Policy.PrepareObservation(state, PolicyMemory.Create(StrategyId.P01, state.Generation))
        );
        Reject(() =>
            Policy.PrepareObservation(
                state,
                new L06PolicyMemory(state.Generation, secondDiscovery: true)
            )
        );
        var recovery = state.Observe(0, new Placement(0, 3));
        Reject(() =>
            Policy.PrepareObservation(
                recovery,
                PolicyMemory.Create(StrategyId.L08, recovery.Generation)
            )
        );
        var lastPreset = new Preset("last-item"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        Reject(() =>
            Policy.PrepareObservation(new(lastPreset), PolicyMemory.Create(StrategyId.L08))
        );
        var plan = Policy.PrepareObservation(state, memory);
        Reject(() => ObservationPolicyEvaluator.Evaluate<L06Strategy>(plan, bundle));
        Reject(() => ObservationPolicyEvaluator.Evaluate<P01Strategy>(plan, bundle));
        var eval = ObservationPolicyEvaluator.Evaluate(plan, bundle);
        Check(
            ObservationPolicyEvaluator.Evaluate<L08Strategy>(plan, bundle).Cell == eval.Cell,
            "Typed observation evaluation changed the selected cell."
        );
        Reject(() => Policy.Finish(Policy.PrepareObservation(state, memory), eval));
    }

    [Test]
    public void MissingAndInconsistentChildrenCannotProduceAProposal()
    {
        var preset = new Preset("invalid-child-policy"u8, new(1, 1, 2), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 1, 4));
        using var arena = new WorkerArena();
        var bundle = new ObservationKernel().Evaluate(state, arena);
        var plan = Policy.PrepareObservation(
            state,
            PolicyMemory.Create(StrategyId.L08, state.Generation)
        );
        Reject(() =>
            ObservationPolicyEvaluator.Evaluate(
                plan,
                new(state, bundle.Parent, [], bundle.MissChildren.ToArray())
            )
        );
        Reject(() =>
            ObservationPolicyEvaluator.Evaluate(
                plan,
                new(state, bundle.Parent, bundle.HitChildren.ToArray(), [])
            )
        );
        var changed = bundle.HitChildren.ToArray();
        changed[0] = new(
            changed[0].Placement,
            new(changed[0].Summary.Total, changed[0].Summary.Hits.ToArray(), true)
        );
        Reject(() =>
            ObservationPolicyEvaluator.Evaluate(
                plan,
                new(state, bundle.Parent, changed, bundle.MissChildren.ToArray())
            )
        );
        var duplicate = bundle.MissChildren.ToArray();
        duplicate[1] = duplicate[0];
        Reject(() =>
            ObservationPolicyEvaluator.Evaluate(
                plan,
                new(state, bundle.Parent, bundle.HitChildren.ToArray(), duplicate)
            )
        );
    }

    private static int SelectSynthetic(
        StrategyId strategy,
        UInt128 n,
        UInt128[] scores,
        UInt128[] parentHits,
        bool approximate
    )
    {
        var preset = new Preset("synthetic-policy"u8, new(1, 1, 2), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        var candidates = new CandidateMass[scores.Length];
        var hits = new UInt128[45];
        var hitChildren = new HitObservation[scores.Length];
        var missChildren = new MissObservation[scores.Length];
        for (int i = 0; i < scores.Length; i++)
        {
            var placement = new Placement(0, 1UL << i);
            candidates[i] = new(placement, parentHits[i]);
            hits[i] = parentHits[i];
            var hitRow = new UInt128[45];
            hitRow[44] = strategy == StrategyId.L06 ? scores[i] : 0;
            hitChildren[i] = new(placement, new(parentHits[i], hitRow, approximate));
            var missRow = new UInt128[45];
            missRow[44] = strategy == StrategyId.L08 ? 2 * n - parentHits[i] - scores[i] : 0;
            missChildren[i] = new(i, new(n - parentHits[i], missRow, approximate));
        }
        ulong g = (1UL << scores.Length) - 1;
        var parent = new ExactAnalysis(n, candidates, hits, g, g);
        var bundle = new ObservationBundle(state, parent, hitChildren, missChildren);
        var plan = Policy.PrepareObservation(state, PolicyMemory.Create(strategy));
        return Policy.Finish(plan, ObservationPolicyEvaluator.Evaluate(plan, bundle)).Cell;
    }

    private static List<Placement[]> TinyWorlds()
    {
        var worlds = new List<Placement[]>();
        for (int r = 0; r < 2; r++)
        for (int c = 0; c < 3; c++)
            foreach (var (dr, dc) in new[] { (0, 1), (1, 0) })
            {
                if (r + dr >= 2 || c + dc >= 3)
                    continue;
                ulong domino = (1UL << (9 * r + c)) | (1UL << (9 * (r + dr) + c + dc));
                for (int sr = 0; sr < 2; sr++)
                for (int sc = 0; sc < 3; sc++)
                {
                    ulong singleton = 1UL << (9 * sr + sc);
                    if ((domino & singleton) == 0)
                        worlds.Add([new(0, domino), new(1, singleton)]);
                }
            }
        return worlds;
    }

    private static int IndependentChoice(Placement[][] worlds, StrategyId strategy)
    {
        int[] hits = Enumerable
            .Range(0, 45)
            .Select(c => worlds.Count(w => w.Any(p => (p.Mask & (1UL << c)) != 0)))
            .ToArray();
        int Score(int cell)
        {
            int sum = 0;
            foreach (
                var group in worlds.GroupBy(w =>
                    w.FirstOrDefault(p => (p.Mask & (1UL << cell)) != 0)
                )
            )
            {
                if (group.Key.Mask == 0 && strategy == StrategyId.L06)
                    continue;
                var remaining = group.Select(w => w.Where(p => p != group.Key).ToArray()).ToArray();
                sum += Enumerable
                    .Range(0, 45)
                    .Max(c =>
                        c == cell ? 0 : remaining.Count(w => w.Any(p => (p.Mask & (1UL << c)) != 0))
                    );
            }
            return strategy == StrategyId.L06 ? sum : 2 * worlds.Length - hits[cell] - sum;
        }
        var eligible = Enumerable.Range(0, 45).Where(c => hits[c] != 0);
        return (
            strategy == StrategyId.L06 ? eligible.OrderByDescending(Score) : eligible.OrderBy(Score)
        )
            .ThenByDescending(c => hits[c])
            .ThenBy(c => c)
            .First();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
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
        throw new InvalidOperationException("Invalid observation policy request was accepted.");
    }
}
