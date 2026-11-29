using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public abstract record PolicyMemory
{
    private protected PolicyMemory(StrategyBinding definition, int generation) =>
        (Definition, Generation) = (definition, generation);

    internal StrategyBinding Definition { get; }

    public static PolicyMemory Create(StrategyId strategy, int generation = 0) =>
        strategy switch
        {
            StrategyId.G07 => new StatelessPolicyMemory(
                StrategyBinding<G07Strategy>.Instance,
                generation
            ),
            StrategyId.G10 => new StatelessPolicyMemory(
                StrategyBinding<G10Strategy>.Instance,
                generation
            ),
            StrategyId.C06 => new StatelessPolicyMemory(
                StrategyBinding<C06Strategy>.Instance,
                generation
            ),
            StrategyId.P01 => new StatelessPolicyMemory(
                StrategyBinding<P01Strategy>.Instance,
                generation
            ),
            StrategyId.L06 => new L06PolicyMemory(generation),
            StrategyId.L08 => new StatelessPolicyMemory(
                StrategyBinding<L08Strategy>.Instance,
                generation
            ),
            StrategyId.L15 => new L15PolicyMemory(generation),
            StrategyId.H11 => new StatelessPolicyMemory(
                StrategyBinding<H11Strategy>.Instance,
                generation
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(strategy)),
        };

    public StrategyId Strategy => Definition.Id;
    public int Generation { get; init; }
    public PublicState? BoundState { get; init; }

    internal virtual void Validate(PublicState state) { }

    internal virtual PolicyMemory Advance(Observation observation) =>
        this with
        {
            Generation = observation.After.Generation,
            BoundState = observation.After,
        };
}

internal sealed record StatelessPolicyMemory : PolicyMemory
{
    internal StatelessPolicyMemory(StrategyBinding definition, int generation)
        : base(definition, generation) { }
}

public sealed record L06PolicyMemory : PolicyMemory
{
    private readonly bool secondDiscovery;

    public L06PolicyMemory(int generation = 0, bool secondDiscovery = false)
        : base(StrategyBinding<L06Strategy>.Instance, generation) =>
        this.secondDiscovery = secondDiscovery;

    public bool SecondDiscovery => secondDiscovery;

    internal override PolicyMemory Advance(Observation observation) =>
        new L06PolicyMemory(
            observation.After.Generation,
            observation.IsRecovery ? secondDiscovery : !secondDiscovery && observation.IsDiscovery
        )
        {
            BoundState = observation.After,
        };
}

public sealed record L15PolicyMemory : PolicyMemory
{
    private int[] order;
    private int cursor;

    public L15PolicyMemory(int generation = 0, ReadOnlySpan<int> order = default, int cursor = 0)
        : base(StrategyBinding<L15Strategy>.Instance, generation)
    {
        this.order = order.ToArray();
        this.cursor = cursor;
    }

    public ReadOnlySpan<int> Order => order;
    public int Cursor => cursor;
    internal int[] OwnedOrder => order;

    public L15PolicyMemory WithPlan(ReadOnlySpan<int> order, int cursor = 0) =>
        WithOrder(order.ToArray(), cursor);

    public L15PolicyMemory WithCursor(int cursor) => WithOrder(order, cursor);

    internal L15PolicyMemory WithOrder(int[] ownedOrder, int cursor)
    {
        if (ReferenceEquals(order, ownedOrder) && this.cursor == cursor)
            return this;
        L15PolicyMemory next = this with { };
        next.order = ownedOrder;
        next.cursor = cursor;
        return next;
    }

    internal override void Validate(PublicState state)
    {
        if (
            cursor < 0
            || (
                order.Length == 0
                    ? cursor != 0
                    : state.RemainingCount != 2
                        || order.Length > Cells.Count
                        || cursor >= order.Length
            )
        )
            ThrowHelper.ThrowIfInvalidOperation("Invalid retained search order.");
        ulong seen = 0;
        foreach (int cell in order)
        {
            if (cell is < 0 or >= Cells.Count || (seen & (1UL << cell)) != 0)
                ThrowHelper.ThrowIfInvalidOperation("Invalid retained search order.");
            seen |= 1UL << cell;
        }
    }

    internal override PolicyMemory Advance(Observation observation)
    {
        L15PolicyMemory next = this with
        {
            Generation = observation.After.Generation,
            BoundState = observation.After,
        };
        if (observation.IsDiscovery)
        {
            next.order = [];
            next.cursor = 0;
        }
        else if (!observation.IsRecovery && order.Length != 0)
            next.cursor++;
        return next;
    }
}
