using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public sealed class PolicyEvaluator
{
    private readonly Preset preset;
    private readonly ObservationBroker broker;
    private readonly ContinuationSolver continuation;
    private readonly ContinuationSolver nestedContinuation;
    private readonly OpeningBook[] books;
    private readonly Action<bool>? bookLookup;

    public PolicyEvaluator(
        Preset preset,
        ObservationBroker broker,
        OpeningBookCatalog? openingBooks = null,
        Action<bool>? bookLookup = null
    )
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(broker);
        (this.preset, this.broker) = (preset, broker);
        books = openingBooks?.ForPreset(preset) ?? [];
        this.bookLookup = bookLookup;
        continuation = new(broker.Scheduler);
        nestedContinuation = new(broker.Scheduler);
    }

    public async Task<PolicyEvaluation> EvaluateAsync(
        PolicyPlan plan,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            broker.LifetimeToken
        );
        cancellationToken = lifetime.Token;
        cancellationToken.ThrowIfCancellationRequested();
        if (!plan.State.Preset.ValueEquals(preset) || plan.Mode != PolicyEvaluationMode.Runtime)
            ThrowHelper.ThrowIfInvalidOperation(
                "Runtime policy requires its matching preset and evaluation mode."
            );
        Policy.ValidateMemory(plan.State, plan.Memory);
        if (plan.State.KnownUnopened != 0)
            return new(plan, Cells.First(plan.State.KnownUnopened), 0);

        foreach (var book in books)
            if (book.Strategy == plan.Strategy)
            {
                bool found = book.TryGet(plan.State, out var move);
                bookLookup?.Invoke(found);
                if (found)
                    return new(plan, move.Cell, move.G);
                break;
            }

        return await plan
            .Definition.SelectAsync(this, plan, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<PolicyEvaluation> SelectObservationAsync<TStrategy>(
        PolicyPlan plan,
        CancellationToken cancellationToken
    )
        where TStrategy : struct
    {
        using var bundle = await broker
            .RequestAsync(plan.State, cancellationToken)
            .ConfigureAwait(false);
        return await broker
            .Scheduler.RunAsync(
                (_, _) => ObservationPolicyEvaluator.Evaluate<TStrategy>(plan, bundle.Bundle),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    internal async Task<PolicyEvaluation> SelectSupportAsync<TStrategy>(
        PolicyPlan plan,
        CancellationToken cancellationToken
    )
        where TStrategy : struct
    {
        if (plan.State.RemainingCount >= 2)
            return await broker
                .Scheduler.RunAsync(
                    (arena, token) =>
                        SupportKernel.Select<TStrategy, PolicyEvaluation>(
                            plan.State,
                            arena,
                            (eligible, candidates) =>
                            {
                                if (typeof(TStrategy) == typeof(C06Strategy))
                                    arena.Reserve(ReferencePolicyEvaluator.CoverWorkspaceBytes);
                                return new PolicyEvaluation(
                                    plan,
                                    typeof(TStrategy) == typeof(G07Strategy)
                                        ? ReferencePolicyEvaluator.SelectGrid(preset, eligible)
                                        : ReferencePolicyEvaluator.SelectCover(
                                            eligible,
                                            candidates,
                                            token
                                        ),
                                    eligible
                                );
                            },
                            token
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        using var lease = await broker
            .RequestParentAsync(plan.State, cancellationToken)
            .ConfigureAwait(false);
        ExactAnalysis parent = lease.Parent;
        return await broker
            .Scheduler.RunAsync(
                (arena, token) =>
                {
                    int selected;
                    if (typeof(TStrategy) == typeof(G07Strategy))
                        selected = ReferencePolicyEvaluator.SelectGrid(preset, parent);
                    else
                    {
                        arena.Begin();
                        try
                        {
                            arena.Reserve(ReferencePolicyEvaluator.CoverWorkspaceBytes);
                            selected = ReferencePolicyEvaluator.SelectCover(parent, token);
                        }
                        finally
                        {
                            arena.Reset();
                        }
                    }
                    return new PolicyEvaluation(plan, selected, parent.G);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    internal async Task<PolicyEvaluation> SelectAdaptiveGridAsync(
        PolicyPlan plan,
        CancellationToken cancellationToken
    )
    {
        using var lease = await broker
            .RequestParentAsync(plan.State, cancellationToken)
            .ConfigureAwait(false);
        ExactAnalysis parent = lease.Parent;
        return await broker
            .Scheduler.RunAsync(
                (_, token) =>
                    new PolicyEvaluation(
                        plan,
                        plan.State.RemainingCount == 1
                            ? GridRolloutPolicy.Select(preset, parent, token)
                            : GridRolloutPolicy.SelectHit(preset, parent, token),
                        parent.G
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    internal async Task<PolicyEvaluation> SelectP01Async(
        PolicyPlan plan,
        CancellationToken cancellationToken
    )
    {
        ExactAnalysis parent = await RetainedParentAsync(plan.State, cancellationToken)
            .ConfigureAwait(false);
        int selected = await SelectP01Async(plan.State, parent, token: cancellationToken)
            .ConfigureAwait(false);
        return new(plan, selected, parent.G);
    }

    internal async Task<PolicyEvaluation> SelectOrderAsync(
        PolicyPlan plan,
        CancellationToken cancellationToken
    )
    {
        var memory = (L15PolicyMemory)plan.Memory;
        int[] order = memory.OwnedOrder;
        int cursor = memory.Cursor;
        if (order.Length == 0)
        {
            using var admission = await broker
                .Resources.AcquireContinuationAsync(cancellationToken)
                .ConfigureAwait(false);
            var planner = new FirstDiscoveryPlanner(
                broker.Scheduler,
                RetainedParentAsync,
                (state, parent, token) =>
                    SelectP01Async(state, parent, admitted: true, token: token),
                lastItemCost: (state, token) =>
                    broker.Scheduler.RunAsync((_, ct) => SingleItemPolicy.Cost(state, ct), token)
            );
            FirstDiscoveryPlan result = await planner
                .PlanAsync(plan.State, cancellationToken)
                .ConfigureAwait(false);
            order = result.OwnedOrder;
            cursor = 0;
        }
        using var lease = await broker
            .RequestParentAsync(plan.State, cancellationToken)
            .ConfigureAwait(false);
        ExactAnalysis parent = lease.Parent;
        return await broker
            .Scheduler.RunAsync(
                (_, _) =>
                {
                    while (cursor < order.Length && parent.Hits[order[cursor]] == 0)
                        cursor++;
                    if (cursor == order.Length)
                        ThrowHelper.ThrowIfInvalidOperation(
                            "Retained order ended without discovery."
                        );
                    return new PolicyEvaluation(
                        plan,
                        order[cursor],
                        parent.G,
                        memory.WithOrder(order, cursor)
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<ExactAnalysis> RetainedParentAsync(
        PublicState state,
        CancellationToken token
    )
    {
        using var lease = await broker.RequestParentAsync(state, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // The immutable parent arrays remain valid after the broker lease is released.
        return lease.Parent;
    }

    private async Task<int> SelectP01Async(
        PublicState state,
        ExactAnalysis parent,
        bool admitted = false,
        CancellationToken token = default
    )
    {
        if (state.RemainingCount == 1)
            return await broker
                .Scheduler.RunAsync((_, ct) => SingleItemPolicy.Select(state, ct), token)
                .ConfigureAwait(false);
        var request = await broker
            .Scheduler.RunAsync(
                (_, sliceToken) =>
                {
                    UInt128 maximum = 0;
                    Span<int> top = stackalloc int[Cells.Count];
                    int count = 0;
                    foreach (int cell in Cells.Indices(parent.G))
                    {
                        if (parent.Hits[cell] > maximum)
                        {
                            maximum = parent.Hits[cell];
                            count = 0;
                        }
                        if (parent.Hits[cell] == maximum)
                            top[count++] = cell;
                    }
                    if (count == 0)
                        ThrowHelper.ThrowIfInvalidOperation(
                            "Nonterminal parent has no candidates."
                        );
                    int[] cells = top[..count].ToArray();
                    bool shortcut =
                        state.IsInitial
                        || cells.Length == 1
                        || ReferencePolicyEvaluator.OneOrbit(parent, cells, sliceToken);
                    return (Cells: cells, Shortcut: shortcut);
                },
                token
            )
            .ConfigureAwait(false);
        if (request.Shortcut)
            return request.Cells[0];
        if (admitted)
        {
            ContinuationResult nested = await nestedContinuation
                .SolveOwnedAsync(state, parent, request.Cells, token)
                .ConfigureAwait(false);
            return nested.BestCell;
        }
        using var admission = await broker
            .Resources.AcquireContinuationAsync(token)
            .ConfigureAwait(false);
        ContinuationResult result = await continuation
            .SolveOwnedAsync(state, parent, request.Cells, token)
            .ConfigureAwait(false);
        return result.BestCell;
    }
}

public sealed class PolicyEvaluationScope : IAsyncDisposable
{
    private readonly OpeningBookCatalog? books;
    private long bookHits,
        bookMisses;

    internal PolicyEvaluationScope(ObservationBroker broker, OpeningBookCatalog? books = null) =>
        (Broker, this.books) = (broker, books);

    public ObservationBroker Broker { get; }

    public long BookHits => Interlocked.Read(ref bookHits);
    public long BookMisses => Interlocked.Read(ref bookMisses);

    public PolicyEvaluator ForPreset(Preset preset) =>
        new(
            preset,
            Broker,
            openingBooks: books,
            bookLookup: hit =>
            {
                if (hit)
                    Interlocked.Increment(ref bookHits);
                else
                    Interlocked.Increment(ref bookMisses);
            }
        );

    public ValueTask DisposeAsync() => Broker.DisposeAsync();
}

public sealed class PolicyEvaluatorFactory(ObservationBrokerFactory brokers)
{
    public PolicyEvaluationScope Create(
        ObservationBrokerOptions? options = null,
        RunResources? resources = null,
        OpeningBookCatalog? openingBooks = null
    ) => new(brokers.Create(options, resources), openingBooks);
}
