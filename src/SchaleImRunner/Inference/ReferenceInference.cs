using System.Collections.ObjectModel;
using System.Numerics;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

public readonly record struct CandidateMass(Placement Placement, UInt128 Mass);

public sealed class ExactAnalysis
{
    private readonly CandidateMass[] candidates;
    private readonly UInt128[] hits;
    public UInt128 Total { get; }
    public ReadOnlySpan<CandidateMass> Candidates => candidates;
    public ReadOnlySpan<UInt128> Hits => hits;
    public ulong W { get; }
    public ulong G { get; }

    internal ExactAnalysis(
        UInt128 total,
        CandidateMass[] candidates,
        UInt128[] hits,
        ulong w,
        ulong g
    )
    {
        Total = total;
        this.candidates = candidates;
        this.hits = hits;
        W = w;
        G = g;
    }

    internal ChildSummary ToChildSummary() => new(Total, hits, false);

    internal static void ValidateTotal(UInt128 total, UInt128? expectedTotal = null)
    {
        if (expectedTotal is { } expected && total != expected)
            throw new InvalidOperationException("Child posterior total disagrees with its parent.");
        if (total == 0)
            throw new InconsistentPublicStateException();
    }
}

public sealed record ExactObservationSummary(
    ExactAnalysis Parent,
    ReadOnlyDictionary<Placement, UInt128> HitBest,
    ReadOnlyDictionary<int, UInt128> MissBest
);

public sealed class ReferenceInference
{
    public static ReadOnlySpan<byte> ExactReferenceProfile => "exact-reference-v1"u8;
    private readonly Preset preset;
    private readonly int? maxStates;
    private readonly Placement[] placements;

    public ReferenceInference(Preset preset, int? maxStates = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ThrowHelper.ThrowIfNegativeOrZero(maxStates);
        this.preset = preset;
        this.maxStates = maxStates;
        var all = new List<Placement>();
        for (var index = 0; index < preset.Kinds.Length; index++)
        {
            var kind = preset.Kinds[index];
            foreach (var mask in Cells.Placements(kind.Height, kind.Width))
                all.Add(new(index, mask));
        }
        placements = all.ToArray();
    }

    public ExactAnalysis Analyze(
        PublicState state,
        CancellationToken cancellationToken = default
    ) => Analyze(state, new WorkLimit(maxStates, cancellationToken));

    public ExactObservationSummary AnalyzeChildren(
        PublicState state,
        CancellationToken cancellationToken = default
    )
    {
        var work = new WorkLimit(maxStates, cancellationToken);
        var parent = Analyze(state, work);
        var hitBest = new Dictionary<Placement, UInt128>();
        foreach (var candidate in parent.Candidates)
        {
            var child = Analyze(
                state.Observe(Cells.First(candidate.Placement.Mask), candidate.Placement),
                work,
                candidate.Mass
            );
            hitBest.Add(candidate.Placement, Maximum(child.Hits));
        }
        var missBest = new Dictionary<int, UInt128>();
        foreach (var cell in Cells.Indices(parent.G))
        {
            if (parent.Total == parent.Hits[cell])
                continue;
            var child = Analyze(state.Observe(cell, null), work, parent.Total - parent.Hits[cell]);
            missBest.Add(cell, Maximum(child.Hits));
        }
        return new(
            parent,
            new ReadOnlyDictionary<Placement, UInt128>(hitBest),
            new ReadOnlyDictionary<int, UInt128>(missBest)
        );
    }

    private ExactAnalysis Analyze(PublicState state, WorkLimit work, UInt128? expectedTotal = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        work.Check();
        if (!preset.Kinds.SequenceEqual(state.Preset.Kinds))
            throw new ArgumentException(
                "Public state uses a different preset geometry or counts.",
                nameof(state)
            );
        Span<Placement> enabledBuffer =
            placements.Length <= Cells.StackallocThreshold
                ? stackalloc Placement[placements.Length]
                : new Placement[placements.Length];
        var enabledCount = 0;
        foreach (var placement in placements)
            if (
                state.Remaining[placement.Kind] > 0
                && (placement.Mask & state.Unknown) == placement.Mask
            )
                enabledBuffer[enabledCount++] = placement;
        var enabled = enabledBuffer[..enabledCount];
        bool narrow = CountBound(state, enabled) <= ulong.MaxValue;
        Span<int> remaining = stackalloc int[state.Remaining.Length];
        state.Remaining.CopyTo(remaining);
        UInt128 total = narrow
            ? Count<ulong>(state.Unknown, remaining, enabled, work)
            : Count<UInt128>(state.Unknown, remaining, enabled, work);
        ExactAnalysis.ValidateTotal(total, expectedTotal);
        Span<CandidateMass> candidates =
            enabled.Length <= Cells.StackallocThreshold
                ? stackalloc CandidateMass[enabled.Length]
                : new CandidateMass[enabled.Length];
        int candidateCount = 0;
        var hits = new UInt128[Cells.Count];
        ulong support = 0;
        // shortcut: each marginal reruns DP; share prefix/suffix when the production graph is introduced.
        foreach (var placement in enabled)
        {
            state.Remaining.CopyTo(remaining);
            remaining[placement.Kind]--;
            UInt128 mass = narrow
                ? Count<ulong>(state.Unknown & ~placement.Mask, remaining, enabled, work)
                : Count<UInt128>(state.Unknown & ~placement.Mask, remaining, enabled, work);
            if (mass == 0)
                continue;
            candidates[candidateCount++] = new(placement, mass);
            support |= placement.Mask;
            foreach (var cell in Cells.Indices(placement.Mask))
                hits[cell] = checked(hits[cell] + mass);
        }
        var g = support;
        if (state.RemainingCount == 1)
        {
            foreach (var cell in Cells.Indices(support))
            foreach (var other in Cells.Indices(support & ~(1UL << cell)))
            {
                var subset = true;
                var strict = false;
                foreach (var candidate in candidates[..candidateCount])
                {
                    var hasCell = (candidate.Placement.Mask & (1UL << cell)) != 0;
                    var hasOther = (candidate.Placement.Mask & (1UL << other)) != 0;
                    if (hasCell && !hasOther)
                    {
                        subset = false;
                        break;
                    }
                    strict |= hasOther && !hasCell;
                }
                if (subset && strict)
                {
                    g &= ~(1UL << cell);
                    break;
                }
            }
        }
        return new(total, candidates[..candidateCount].ToArray(), hits, support, g);
    }

    private static UInt128 Maximum(ReadOnlySpan<UInt128> values)
    {
        var maximum = values[0];
        foreach (var value in values[1..])
            if (value > maximum)
                maximum = value;
        return maximum;
    }

    private static ulong ToScanMask(ulong mask)
    {
        ulong result = 0;
        foreach (var cell in Cells.Indices(mask))
            result |= 1UL << ((cell % Cells.Columns) * Cells.Rows + cell / Cells.Columns);
        return result;
    }

    // Empty/unit branches consume one cell; each other kind has at most two branches consuming >=2.
    // Their induction bound is 4^freeCells; see docs/NUMERIC_BOUNDS.md for the width proof.
    private static UInt128 CountBound(PublicState state, ReadOnlySpan<Placement> enabled)
    {
        UInt128 cap = (UInt128)1 << (2 * BitOperations.PopCount(state.Unknown));
        UInt128 bound = 1;
        Span<int> places = stackalloc int[3];
        places.Clear();
        foreach (var placement in enabled)
            places[placement.Kind]++;
        for (int kind = 0; kind < 3; kind++)
        {
            int n = places[kind],
                k = state.Remaining[kind];
            if (k > n)
                return 0;
            UInt128 combinations = 1;
            for (int i = 1; i <= Math.Min(k, n - k); i++)
                combinations = checked(combinations * (uint)(n - i + 1)) / (uint)i;
            bound = bound > cap / combinations ? cap : checked(bound * combinations);
        }
        return bound;
    }

    private static TCount Count<TCount>(
        ulong unknown,
        Span<int> remaining,
        ReadOnlySpan<Placement> placements,
        WorkLimit work
    )
        where TCount : unmanaged, IBinaryInteger<TCount>
    {
        Span<int> starts = stackalloc int[Cells.Count + 1];
        starts.Clear();
        foreach (var placement in placements)
        {
            if (remaining[placement.Kind] == 0 || (placement.Mask & unknown) != placement.Mask)
                continue;
            starts[BitOperations.TrailingZeroCount(ToScanMask(placement.Mask)) + 1]++;
        }
        for (var i = 1; i < starts.Length; i++)
            starts[i] += starts[i - 1];
        Span<Placement> anchored =
            placements.Length <= Cells.StackallocThreshold
                ? stackalloc Placement[placements.Length]
                : new Placement[placements.Length];
        Span<int> cursors = stackalloc int[Cells.Count];
        starts[..Cells.Count].CopyTo(cursors);
        foreach (var placement in placements)
        {
            if (remaining[placement.Kind] == 0 || (placement.Mask & unknown) != placement.Mask)
                continue;
            var mask = ToScanMask(placement.Mask);
            anchored[cursors[BitOperations.TrailingZeroCount(mask)]++] = new(placement.Kind, mask);
        }
        var memo = new Dictionary<(int Position, ulong Occupied, int R0, int R1, int R2), TCount>();
        return Visit(0, ToScanMask(Cells.All & ~unknown), remaining, anchored, starts, memo, work);
    }

    private static TCount Visit<TCount>(
        int position,
        ulong occupied,
        Span<int> remaining,
        ReadOnlySpan<Placement> anchored,
        ReadOnlySpan<int> starts,
        Dictionary<(int Position, ulong Occupied, int R0, int R1, int R2), TCount> memo,
        WorkLimit work
    )
        where TCount : unmanaged, IBinaryInteger<TCount>
    {
        work.Check();
        while (position < Cells.Count && (occupied & (1UL << position)) != 0)
            position++;
        if (remaining[0] == 0 && remaining[1] == 0 && remaining[2] == 0)
            return TCount.One;
        if (position == Cells.Count)
            return TCount.Zero;
        occupied &= Cells.All << position;
        var key = (position, occupied, remaining[0], remaining[1], remaining[2]);
        if (memo.TryGetValue(key, out var cached))
            return cached;
        work.AddState();
        var count = Visit(position + 1, occupied, remaining, anchored, starts, memo, work);
        foreach (var placement in anchored[starts[position]..starts[position + 1]])
        {
            if (remaining[placement.Kind] == 0 || (occupied & placement.Mask) != 0)
                continue;
            remaining[placement.Kind]--;
            count = checked(
                count
                + Visit(
                    position + 1,
                    occupied | placement.Mask,
                    remaining,
                    anchored,
                    starts,
                    memo,
                    work
                )
            );
            remaining[placement.Kind]++;
        }
        memo.Add(key, count);
        return count;
    }

    private sealed class WorkLimit(int? maximum, CancellationToken token)
    {
        private long states;

        public void Check() => token.ThrowIfCancellationRequested();

        public void AddState()
        {
            Check();
            if (maximum.HasValue && states == maximum.Value)
                throw new InferenceLimitException(maximum.Value);
            states = checked(states + 1);
        }
    }
}

public sealed class InferenceLimitException(int maximum)
    : Exception($"Exact reference inference exceeded its {maximum} state limit.");
