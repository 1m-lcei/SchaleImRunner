namespace SchaleImRunner.Policies;

// Only the per-observation strategy entry is specialized; inference owners and caches stay shared.
internal interface IStrategy
{
    static abstract StrategyId Id { get; }
    static virtual bool SupportsObservation(PolicyMemory memory) => false;
    static abstract Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    );
}

internal readonly struct G07Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.G07;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) => evaluator.SelectSupportAsync<G07Strategy>(plan, token);
}

internal readonly struct G10Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.G10;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) => evaluator.SelectAdaptiveGridAsync(plan, token);
}

internal readonly struct C06Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.C06;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) => evaluator.SelectSupportAsync<C06Strategy>(plan, token);
}

internal readonly struct P01Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.P01;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) => evaluator.SelectP01Async(plan, token);
}

internal readonly struct L06Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.L06;

    public static bool SupportsObservation(PolicyMemory memory) =>
        !((L06PolicyMemory)memory).SecondDiscovery;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) =>
        ((L06PolicyMemory)plan.Memory).SecondDiscovery || plan.State.RemainingCount == 1
            ? evaluator.SelectP01Async(plan, token)
            : evaluator.SelectObservationAsync<L06Strategy>(plan, token);
}

internal readonly struct L08Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.L08;

    public static bool SupportsObservation(PolicyMemory memory) => true;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) =>
        plan.State.RemainingCount == 1
            ? evaluator.SelectP01Async(plan, token)
            : evaluator.SelectObservationAsync<L08Strategy>(plan, token);
}

internal readonly struct L15Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.L15;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) =>
        plan.State.RemainingCount == 2
            ? evaluator.SelectOrderAsync(plan, token)
            : evaluator.SelectP01Async(plan, token);
}

internal readonly struct H11Strategy : IStrategy
{
    public static StrategyId Id => StrategyId.H11;

    public static Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) =>
        plan.State.RemainingCount >= 4
            ? evaluator.SelectSupportAsync<C06Strategy>(plan, token)
            : evaluator.SelectP01Async(plan, token);
}

// One immutable execution binding per strategy; memories store identity and evolving data only.
internal abstract class StrategyBinding(StrategyId id)
{
    internal StrategyId Id { get; } = id;
    internal abstract bool SupportsObservation(PolicyMemory memory);
    internal abstract Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    );
}

internal sealed class StrategyBinding<TStrategy> : StrategyBinding
    where TStrategy : struct, IStrategy
{
    internal static readonly StrategyBinding<TStrategy> Instance = new();

    private StrategyBinding()
        : base(TStrategy.Id) { }

    internal override bool SupportsObservation(PolicyMemory memory) =>
        TStrategy.SupportsObservation(memory);

    internal override Task<PolicyEvaluation> SelectAsync(
        PolicyEvaluator evaluator,
        PolicyPlan plan,
        CancellationToken token
    ) => TStrategy.SelectAsync(evaluator, plan, token);
}
