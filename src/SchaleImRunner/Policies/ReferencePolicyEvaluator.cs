using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public sealed partial class ReferencePolicyEvaluator(Preset preset, int? maxStates = null)
{
    private readonly ReferenceInference inference = new(preset, maxStates);

    public PolicyEvaluation Evaluate(PolicyPlan plan, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (
            !plan.State.Preset.ValueEquals(preset)
            || plan.Mode != PolicyEvaluationMode.Reference
            || plan.State.Generation != plan.Memory.Generation
        )
            ThrowHelper.ThrowIfInvalidOperation(
                "Policy request has a different preset, strategy, generation or profile."
            );
        if (plan.State.KnownUnopened != 0)
            return new(plan, Cells.First(plan.State.KnownUnopened), 0);
        var context = new EvaluationContext(inference, maxStates, cancellationToken);
        ExactAnalysis analysis = context.Analyze(plan.State);
        StrategyId strategy = plan.Strategy switch
        {
            StrategyId.H11 => plan.State.RemainingCount >= 4 ? StrategyId.C06 : StrategyId.P01,
            StrategyId.L06
                when ((L06PolicyMemory)plan.Memory).SecondDiscovery
                    || plan.State.RemainingCount == 1 => StrategyId.P01,
            StrategyId.L08 when plan.State.RemainingCount == 1 => StrategyId.P01,
            StrategyId.L15 when plan.State.RemainingCount != 2 => StrategyId.P01,
            _ => plan.Strategy,
        };
        PolicyMemory draft = plan.Memory;
        int cell;
        switch (strategy)
        {
            case StrategyId.G07:
                cell = SelectGrid(preset, analysis);
                break;
            case StrategyId.G10:
                cell =
                    plan.State.RemainingCount == 1
                        ? context.GridRollout(preset, plan.State, analysis)
                        : context.GridHit(preset, analysis);
                break;
            case StrategyId.C06:
                cell = SelectCover(analysis, cancellationToken);
                break;
            case StrategyId.P01:
                cell = context.P01(plan.State, analysis);
                break;
            case StrategyId.L06:
            case StrategyId.L08:
                cell = context.Lookahead(plan.State, analysis, strategy);
                break;
            case StrategyId.L15:
                var memory = (L15PolicyMemory)plan.Memory;
                int[] order = memory.OwnedOrder;
                int cursor = memory.Cursor;
                if (order.Length == 0)
                {
                    order = context.PlanOrder(plan.State);
                    cursor = 0;
                }
                while (cursor < order.Length && analysis.Hits[order[cursor]] == 0)
                    cursor++;
                if (cursor >= order.Length)
                    ThrowHelper.ThrowIfInvalidOperation("Retained order ended without discovery.");
                cell = order[cursor];
                draft = memory.WithOrder(order, cursor);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(plan));
        }
        return new(plan, cell, analysis.G, draft);
    }

    private sealed partial class EvaluationContext(
        ReferenceInference inference,
        int? maxStates,
        CancellationToken token
    )
    {
        private static readonly IEqualityComparer<PublicState> StateComparer =
            new PublicStateComparer();
        private readonly Dictionary<PublicState, ExactAnalysis> analyses = new(StateComparer);
        private readonly Dictionary<PublicState, UInt128> greedyCosts = new(StateComparer);
        private readonly Dictionary<PublicState, UInt128> lastCosts = new(StateComparer);

        private sealed class PublicStateComparer : IEqualityComparer<PublicState>
        {
            public bool Equals(PublicState? left, PublicState? right) =>
                ReferenceEquals(left, right)
                || (left is not null && right is not null && left.ValueEquals(right));

            public int GetHashCode(PublicState state)
            {
                var hash = new HashCode();
                hash.Add(state.Opened);
                foreach (Placement placement in state.Discovered)
                {
                    hash.Add(placement.Kind);
                    hash.Add(placement.Mask);
                }
                return hash.ToHashCode();
            }
        }

        public ExactAnalysis Analyze(PublicState state)
        {
            token.ThrowIfCancellationRequested();
            if (!analyses.TryGetValue(state, out ExactAnalysis? value))
            {
                if (maxStates is { } limit && analyses.Count >= limit)
                    ThrowHelper.ThrowIfInvalidOperation("Reference policy state limit exceeded.");
                analyses.Add(state, value = inference.Analyze(state, token));
            }
            return value;
        }

        private static int Greedy(ExactAnalysis analysis)
        {
            int best = -1;
            foreach (int cell in Cells.Indices(analysis.G))
                if (best < 0 || analysis.Hits[cell] > analysis.Hits[best])
                    best = cell;
            if (best < 0)
                ThrowHelper.ThrowIfInvalidOperation(
                    "Nonterminal analysis has no search candidate."
                );
            return best;
        }

        public int P01(PublicState state, ExactAnalysis analysis)
        {
            int first = Greedy(analysis);
            Span<int> tied = stackalloc int[Cells.Count];
            int tiedCount = 0;
            foreach (int cell in Cells.Indices(analysis.G))
                if (analysis.Hits[cell] == analysis.Hits[first])
                    tied[tiedCount++] = cell;
            tied = tied[..tiedCount];
            if (state.IsInitial || tied.Length == 1 || OneOrbit(analysis, tied, token))
                return first;
            int best = first;
            UInt128 score = ActionCost(state, analysis, first);
            foreach (int cell in tied[1..])
            {
                UInt128 candidate = ActionCost(state, analysis, cell);
                if (candidate < score)
                {
                    best = cell;
                    score = candidate;
                }
            }
            return best;
        }

        private UInt128 ActionCost(PublicState state, ExactAnalysis analysis, int cell)
        {
            UInt128 misses = checked(analysis.Total - analysis.Hits[cell]);
            UInt128 cost = misses;
            if (misses > 0)
                cost = checked(cost + GreedyCost(state.Observe(cell, null)));
            foreach (CandidateMass candidate in analysis.Candidates)
                if ((candidate.Placement.Mask & (1UL << cell)) != 0)
                    cost = checked(
                        cost + GreedyCost(state.Observe(cell, candidate.Placement).RecoverAll())
                    );
            return cost;
        }

        private UInt128 GreedyCost(PublicState state)
        {
            token.ThrowIfCancellationRequested();
            if (state.RemainingCount == 0)
                return (UInt128)0;
            if (!greedyCosts.TryGetValue(state, out UInt128 cost))
            {
                ExactAnalysis analysis = Analyze(state);
                greedyCosts.Add(state, cost = ActionCost(state, analysis, Greedy(analysis)));
            }
            return cost;
        }

        public int Lookahead(PublicState state, ExactAnalysis analysis, StrategyId strategy)
        {
            var summary = inference.AnalyzeChildren(state, token);
            int best = -1;
            UInt128 bestScore = 0;
            foreach (int cell in Cells.Indices(analysis.G))
            {
                token.ThrowIfCancellationRequested();
                UInt128 score = 0;
                foreach (CandidateMass candidate in analysis.Candidates)
                    if ((candidate.Placement.Mask & (1UL << cell)) != 0)
                        score = checked(score + summary.HitBest[candidate.Placement]);
                if (strategy == StrategyId.L08)
                    score = checked(
                        2 * analysis.Total
                        - analysis.Hits[cell]
                        - score
                        - (
                            analysis.Hits[cell] < analysis.Total
                                ? summary.MissBest[cell]
                                : (UInt128)0
                        )
                    );
                bool improves =
                    best < 0
                    || (strategy == StrategyId.L06 ? score > bestScore : score < bestScore);
                if (improves || (score == bestScore && analysis.Hits[cell] > analysis.Hits[best]))
                {
                    best = cell;
                    bestScore = score;
                }
            }
            return best;
        }
    }
}
