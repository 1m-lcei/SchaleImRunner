using Microsoft.Extensions.Logging;
using SchaleImRunner.Model;
using ZLogger;

namespace SchaleImRunner.Policies;

public sealed class OpeningBookGenerator(
    PolicyEvaluatorFactory policies,
    ILogger<OpeningBookGenerator> logger,
    TimeProvider clock
)
{
    public async Task VerifyAsync(OpeningBook book, CancellationToken cancellationToken = default)
    {
        var generated = await GenerateAsync(
                book.Preset,
                book.Strategy,
                book.Depth,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
        if (!generated.Hash.SequenceEqual(book.Hash))
            throw new InvalidDataException(
                "Opening book differs from native public-state generation."
            );
    }

    public async Task<OpeningBook> GenerateAsync(
        Preset preset,
        StrategyId strategy,
        int depth = 4,
        int? maxEntries = null,
        CancellationToken cancellationToken = default
    )
    {
        if (
            !OpeningBook.SupportsStrategy(strategy)
            || depth is < 1 or > Cells.Count
            || preset.Area == 0
        )
            throw new ArgumentException(
                "A book requires an unfinished preset and P01/C06/L08/G10 with depth 1..45."
            );
        ThrowHelper.ThrowIfNegativeOrZero(maxEntries);
        long start = clock.GetTimestamp();
        await using var scope = policies.Create(new() { Workers = 1 });
        var evaluator = scope.ForPreset(preset);
        var moves = new List<OpeningBookMove>();
        var seen = new HashSet<ulong>();
        var pending = new Queue<(PublicState State, int Level)>();
        Add(new(preset), 0);
        while (pending.TryDequeue(out var next))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = next.State;
            var plan = Policy.Prepare(state, PolicyMemory.Create(strategy, state.Generation));
            var evaluation = await evaluator
                .EvaluateAsync(plan, cancellationToken)
                .ConfigureAwait(false);
            var proposal = Policy.Finish(plan, evaluation);
            moves.Add(new(OpeningBook.Key(state), proposal.G, proposal.Cell));
            if (next.Level + 1 >= depth)
                continue;
            using var lease = await scope
                .Broker.RequestParentAsync(state, cancellationToken)
                .ConfigureAwait(false);
            // Enumerate possible observations from exact public mass, never from sampled hidden boards.
            var branches = await scope
                .Broker.Scheduler.RunAsync(
                    (_, token) =>
                    {
                        UInt128 hitMass = 0;
                        var children = new List<PublicState>();
                        foreach (var candidate in lease.Parent.Candidates)
                        {
                            token.ThrowIfCancellationRequested();
                            if ((candidate.Placement.Mask & Cells.Bit(proposal.Cell)) == 0)
                                continue;
                            if (candidate.Mass == 0)
                                ThrowHelper.ThrowIfInvalidOperation(
                                    "A public observation has zero mass."
                                );
                            hitMass = checked(hitMass + candidate.Mass);
                            children.Add(
                                state.Observe(proposal.Cell, candidate.Placement).RecoverAll()
                            );
                        }
                        if (
                            hitMass > lease.Parent.Total
                            || hitMass != lease.Parent.Hits[proposal.Cell]
                        )
                            ThrowHelper.ThrowIfInvalidOperation(
                                "Public observation masses do not preserve the posterior."
                            );
                        if (hitMass < lease.Parent.Total)
                            children.Add(state.Observe(proposal.Cell, null));
                        return children;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            foreach (var child in branches)
                Add(child, next.Level + 1);
        }
        var book = new OpeningBook(
            preset,
            strategy,
            depth,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(moves)
        );
        logger.ZLogInformation(
            $"Opening book generated preset={System.Text.Encoding.UTF8.GetString(preset.Id)} strategy={strategy} depth={depth} entries={book.EntryCount} sha256={System.Text.Encoding.UTF8.GetString(book.Hash)} elapsedMilliseconds={clock.GetElapsedTime(start).TotalMilliseconds}."
        );
        return book;

        void Add(PublicState state, int level)
        {
            if (state.RemainingCount == 0 || !seen.Add(OpeningBook.Key(state)))
                return;
            if (maxEntries is { } limit && seen.Count > limit)
                ThrowHelper.ThrowIfInvalidOperation(
                    "Opening book exceeded its entry limit; no partial book was produced."
                );
            pending.Enqueue((state, level));
        }
    }
}
