using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public sealed class FirstDiscoveryPlan
{
    private readonly int[] order;

    internal FirstDiscoveryPlan(int[] order, UInt128 cost, UInt128 baselineCost, int candidates) =>
        (this.order, Cost, BaselineCost, CandidateCount) = (order, cost, baselineCost, candidates);

    public ReadOnlySpan<int> Order => order;
    internal int[] OwnedOrder => order;
    public UInt128 Cost { get; }
    public UInt128 BaselineCost { get; }
    public int CandidateCount { get; }
}

public sealed class FirstDiscoveryPlanner
{
    private readonly CpuScheduler scheduler;
    private readonly Func<PublicState, CancellationToken, Task<ExactAnalysis>> analyze;
    private readonly Func<PublicState, ExactAnalysis, CancellationToken, Task<int>> selectP01;
    private readonly Func<PublicState, CancellationToken, Task<UInt128>>? lastItemCost;

    public FirstDiscoveryPlanner(
        CpuScheduler scheduler,
        Func<PublicState, CancellationToken, Task<ExactAnalysis>> analyze,
        Func<PublicState, ExactAnalysis, CancellationToken, Task<int>> selectP01,
        Func<PublicState, CancellationToken, Task<UInt128>>? lastItemCost = null
    )
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(analyze);
        ArgumentNullException.ThrowIfNull(selectP01);
        (this.scheduler, this.analyze, this.selectP01) = (scheduler, analyze, selectP01);
        this.lastItemCost = lastItemCost;
    }

    public Task<FirstDiscoveryPlan> PlanAsync(
        PublicState root,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentOutOfRangeException.ThrowIfNotEqual(root.RemainingCount, 2, nameof(root));
        ArgumentOutOfRangeException.ThrowIfNotEqual(root.KnownUnopened, 0UL, nameof(root));
        return new Work(this, root, cancellationToken).PlanAsync();
    }

    private readonly record struct Key(ulong Unknown, int R0, int R1, int R2, bool Initial)
    {
        public static Key From(PublicState state) =>
            new(
                state.Unknown,
                state.Remaining[0],
                state.Remaining[1],
                state.Remaining[2],
                state.IsInitial
            );
    }

    private sealed class Work(
        FirstDiscoveryPlanner owner,
        PublicState root,
        CancellationToken token
    )
    {
        private readonly Dictionary<Key, ExactAnalysis> analyses = [];
        private readonly Dictionary<Key, int> selections = [];
        private readonly Dictionary<Key, UInt128> lastCosts = [];

        private readonly record struct Score(UInt128 Cost, int[] Effective);

        private readonly record struct Step(UInt128 Misses, PublicState[] HitStates);

        private async Task<ExactAnalysis> AnalyzeAsync(PublicState state)
        {
            token.ThrowIfCancellationRequested();
            Key key = Key.From(state);
            if (!analyses.TryGetValue(key, out ExactAnalysis? analysis))
            {
                analysis = await owner.analyze(state, token).ConfigureAwait(false);
                if (
                    analysis.Total == 0
                    || analysis.G == 0
                    || analysis.Hits.Length != Cells.Count
                    || (analysis.G & ~state.Unknown) != 0
                )
                    ThrowHelper.ThrowIfInvalidOperation(
                        "Invalid exact parent supplied to first-discovery planner."
                    );
                analyses.Add(key, analysis);
            }
            return analysis;
        }

        private async Task<int> SelectAsync(PublicState state, ExactAnalysis analysis)
        {
            Key key = Key.From(state);
            if (!selections.TryGetValue(key, out int cell))
            {
                cell = await owner.selectP01(state, analysis, token).ConfigureAwait(false);
                bool valid = cell is >= 0 and < Cells.Count && (analysis.G & (1UL << cell)) != 0;
                foreach (int candidate in Cells.Indices(analysis.G))
                    if (valid && analysis.Hits[candidate] > analysis.Hits[cell])
                        valid = false;
                if (!valid)
                    ThrowHelper.ThrowIfInvalidOperation(
                        "P01 callback returned an invalid maximum-hit action."
                    );
                selections.Add(key, cell);
            }
            return cell;
        }

        public async Task<FirstDiscoveryPlan> PlanAsync()
        {
            ExactAnalysis parent = await AnalyzeAsync(root).ConfigureAwait(false);
            _ = checked(135 * parent.Total);
            var q = new List<int>();
            PublicState state = root;
            while (true)
            {
                ExactAnalysis analysis = await AnalyzeAsync(state).ConfigureAwait(false);
                int cell = await SelectAsync(state, analysis).ConfigureAwait(false);
                q.Add(cell);
                if (analysis.Hits[cell] == analysis.Total)
                    break;
                state = state.Observe(cell, null);
            }
            int[] original = q.ToArray();
            Score baseline = await ScoreAsync(original).ConfigureAwait(false);
            Score best = baseline;
            int[] bestOrder = original;
            int candidates = 1;
            foreach (int cell in Cells.Indices(parent.G))
            {
                for (int position = 0; position < original.Length; position++)
                {
                    int selectedPosition = position;
                    int[] order = await owner
                        .scheduler.RunAsync(
                            (_, cancellation) =>
                            {
                                cancellation.ThrowIfCancellationRequested();
                                bool contains = original.AsSpan().Contains(cell);
                                var result = new int[original.Length + (contains ? 0 : 1)];
                                original.AsSpan(0, selectedPosition).CopyTo(result);
                                result[selectedPosition] = cell;
                                int next = selectedPosition + 1;
                                for (int i = selectedPosition; i < original.Length; i++)
                                    if (original[i] != cell)
                                        result[next++] = original[i];
                                return result;
                            },
                            token
                        )
                        .ConfigureAwait(false);
                    Score score = await ScoreAsync(order).ConfigureAwait(false);
                    candidates++;
                    bool improves = await owner
                        .scheduler.RunAsync(
                            (_, cancellation) =>
                            {
                                cancellation.ThrowIfCancellationRequested();
                                return score.Cost < baseline.Cost
                                    && (
                                        score.Cost < best.Cost
                                        || score.Cost == best.Cost
                                            && (
                                                parent.Hits[score.Effective[0]]
                                                    > parent.Hits[best.Effective[0]]
                                                || parent.Hits[score.Effective[0]]
                                                    == parent.Hits[best.Effective[0]]
                                                    && LexEarlier(score.Effective, best.Effective)
                                            )
                                    );
                            },
                            token
                        )
                        .ConfigureAwait(false);
                    if (improves)
                    {
                        best = score;
                        bestOrder = order;
                    }
                    if (original[position] == cell)
                        break;
                }
            }
            return new(bestOrder, best.Cost, baseline.Cost, candidates);
        }

        private async Task<Score> ScoreAsync(int[] order)
        {
            UInt128 cost = 0;
            var effective = new List<int>(order.Length);
            PublicState state = root;
            foreach (int cell in order)
            {
                ExactAnalysis analysis = await AnalyzeAsync(state).ConfigureAwait(false);
                if (analysis.Hits[cell] == 0)
                    continue;
                effective.Add(cell);
                Step step = await owner
                    .scheduler.RunAsync(
                        (_, cancellation) =>
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var children = new List<PublicState>();
                            foreach (CandidateMass candidate in analysis.Candidates)
                                if ((candidate.Placement.Mask & (1UL << cell)) != 0)
                                    children.Add(
                                        state.Observe(cell, candidate.Placement).RecoverAll()
                                    );
                            return new Step(
                                checked(analysis.Total - analysis.Hits[cell]),
                                children.ToArray()
                            );
                        },
                        token
                    )
                    .ConfigureAwait(false);
                cost = checked(cost + step.Misses);
                foreach (PublicState child in step.HitStates)
                    cost = checked(cost + await LastCostAsync(child).ConfigureAwait(false));
                if (step.Misses == 0)
                    return new(cost, effective.ToArray());
                state = state.Observe(cell, null);
            }
            return ThrowHelper.ThrowIfInvalidOperation<Score>(
                "First-discovery order ended without a guaranteed hit."
            );
        }

        private async Task<UInt128> LastCostAsync(PublicState state)
        {
            token.ThrowIfCancellationRequested();
            Key key = Key.From(state);
            if (lastCosts.TryGetValue(key, out UInt128 cached))
                return cached;
            if (owner.lastItemCost is { } exactLastItemCost)
            {
                UInt128 exact = await exactLastItemCost(state, token).ConfigureAwait(false);
                lastCosts.Add(key, exact);
                return exact;
            }
            ExactAnalysis analysis = await AnalyzeAsync(state).ConfigureAwait(false);
            int cell = await SelectAsync(state, analysis).ConfigureAwait(false);
            UInt128 value = checked(analysis.Total - analysis.Hits[cell]);
            if (value > 0)
                value = checked(
                    value + await LastCostAsync(state.Observe(cell, null)).ConfigureAwait(false)
                );
            lastCosts.Add(key, value);
            return value;
        }

        private static bool LexEarlier(ReadOnlySpan<int> left, ReadOnlySpan<int> right)
        {
            for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
                if (left[i] != right[i])
                    return left[i] < right[i];
            return left.Length < right.Length;
        }
    }
}
