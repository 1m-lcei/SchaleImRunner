using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public enum PolicyEvaluationMode
{
    Runtime,
    Reference,
    Observation,
}

public sealed class PolicyPlan
{
    internal PolicyPlan(PublicState state, PolicyMemory memory, PolicyEvaluationMode mode) =>
        (State, Memory, Mode) = (state, memory, mode);

    public StrategyId Strategy => Memory.Strategy;
    public PublicState State { get; }
    public PolicyMemory Memory { get; }
    public PolicyEvaluationMode Mode { get; }
    internal StrategyBinding Definition => Memory.Definition;
}

public sealed class PolicyEvaluation
{
    internal PolicyEvaluation(PolicyPlan plan, int cell, ulong g)
        : this(plan, cell, g, plan.Memory) { }

    internal PolicyEvaluation(PolicyPlan plan, int cell, ulong g, PolicyMemory draft) =>
        (Plan, Cell, G, Draft) = (plan, cell, g, draft);

    public PolicyPlan Plan { get; }
    public int Cell { get; }
    public ulong G { get; }
    public PolicyMemory Draft { get; }
}

public sealed class PolicyProposal
{
    internal PolicyProposal(PolicyPlan plan, int cell, ulong g, PolicyMemory draft) =>
        (Plan, Cell, G, Draft) = (plan, cell, g, draft);

    public PolicyPlan Plan { get; }
    public int Cell { get; }
    public ulong G { get; }
    public PolicyMemory Draft { get; }
}

public static class Policy
{
    public static ReadOnlySpan<byte> ReferenceProfile =>
        Inference.ReferenceInference.ExactReferenceProfile;

    // A scoring-contract identifier, not the device chosen for an individual request.
    public static ReadOnlySpan<byte> RuntimeProfile => "runner-cpu-fma-v1"u8;

    public static PolicyPlan Prepare(PublicState state, PolicyMemory memory)
    {
        ValidateMemory(state, memory);
        return new(state, memory, PolicyEvaluationMode.Runtime);
    }

    public static PolicyPlan PrepareObservation(PublicState state, PolicyMemory memory)
    {
        ValidateMemory(state, memory);
        if (!SupportsObservation(state, memory))
            ThrowHelper.ThrowIfInvalidOperation(
                "Observation evaluation requires an L06 first-stage or L08 search with at least two remaining items."
            );
        return new(state, memory, PolicyEvaluationMode.Observation);
    }

    internal static bool SupportsObservation(PublicState state, PolicyMemory memory) =>
        state.KnownUnopened == 0
        && state.RemainingCount > 1
        && memory.Definition.SupportsObservation(memory);

    private static bool KnownMode(PolicyPlan plan) =>
        plan.Mode switch
        {
            PolicyEvaluationMode.Runtime or PolicyEvaluationMode.Reference => true,
            PolicyEvaluationMode.Observation => SupportsObservation(plan.State, plan.Memory),
            _ => false,
        };

    public static PolicyPlan PrepareReference(PublicState state, PolicyMemory memory)
    {
        ValidateMemory(state, memory);
        return new(state, memory, PolicyEvaluationMode.Reference);
    }

    internal static void ValidateMemory(PublicState state, PolicyMemory memory)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(memory);
        if (
            state.IsComplete
            || memory.Generation != state.Generation
            || memory.BoundState is not null && !memory.BoundState.ValueEquals(state)
        )
            ThrowHelper.ThrowIfInvalidOperation(
                "Policy memory must match an unfinished public state generation."
            );
        memory.Validate(state);
    }

    public static PolicyProposal Finish(PolicyPlan plan, PolicyEvaluation evaluation)
    {
        if (
            !ReferenceEquals(plan, evaluation.Plan)
            || !KnownMode(plan)
            || plan.State.Generation != plan.Memory.Generation
        )
            ThrowHelper.ThrowIfInvalidOperation(
                "Evaluation belongs to a different policy request."
            );
        ulong bit = 1UL << evaluation.Cell;
        if (
            evaluation.Cell is < 0 or >= Cells.Count
            || (bit & plan.State.Opened) != 0
            || (
                plan.State.KnownUnopened != 0
                    ? evaluation.Cell != Cells.First(plan.State.KnownUnopened)
                    : (bit & evaluation.G) == 0
            )
        )
            ThrowHelper.ThrowIfInvalidOperation("Evaluation selected an illegal action.");
        PolicyMemory draft = evaluation.Draft;
        if (!ReferenceEquals(draft, plan.Memory))
        {
            if (
                plan.Memory is not L15PolicyMemory
                || draft is not L15PolicyMemory
                || draft.Generation != plan.Memory.Generation
                || !ReferenceEquals(draft.BoundState, plan.Memory.BoundState)
            )
                ThrowHelper.ThrowIfInvalidOperation(
                    "An evaluation may only replace its L15 retained plan."
                );
            draft.Validate(plan.State);
        }
        return new(plan, evaluation.Cell, evaluation.G, draft);
    }

    public static PolicyMemory Apply(
        PolicyMemory memory,
        PolicyProposal proposal,
        Observation observation
    )
    {
        PolicyPlan plan = proposal.Plan;
        if (
            memory != plan.Memory
            || memory.Generation != observation.Before.Generation
            || !plan.State.ValueEquals(observation.Before)
            || proposal.Cell != observation.Cell
            || plan.Strategy != memory.Strategy
            || !KnownMode(plan)
        )
            ThrowHelper.ThrowIfInvalidOperation(
                "Observation does not match the pending policy proposal."
            );
        return proposal.Draft.Advance(observation);
    }
}
