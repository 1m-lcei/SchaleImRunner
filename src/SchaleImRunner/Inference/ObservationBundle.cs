using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

public sealed class ChildSummary
{
    private readonly UInt128[] hits;
    public UInt128 Total { get; }
    public ReadOnlySpan<UInt128> Hits => hits;
    public ulong W { get; }
    public UInt128 BestHit { get; }
    public bool WasApproximate { get; }

    internal ChildSummary(UInt128 total, UInt128[] hits, bool approximate)
    {
        Total = total;
        this.hits = hits;
        WasApproximate = approximate;
        for (int i = 0; i < hits.Length; i++)
        {
            if (hits[i] > total)
                throw new ArithmeticException("Child mass exceeds total.");
            if (hits[i] != 0)
                W |= 1UL << i;
            if (hits[i] > BestHit)
                BestHit = hits[i];
        }
    }
}

public readonly record struct HitObservation(Placement Placement, ChildSummary Summary);

public readonly record struct MissObservation(int Cell, ChildSummary Summary);

public sealed class ObservationBundle
{
    private readonly HitObservation[] hits;
    private readonly MissObservation[] misses;
    private readonly PosteriorKey key;
    public int LogicalParentCountMemoNodes { get; }
    public int PositiveNodeCount { get; }
    public bool UsesWideLogicalCount { get; }
    public ExactAnalysis Parent { get; }
    public ReadOnlySpan<HitObservation> HitChildren => hits;
    public ReadOnlySpan<MissObservation> MissChildren => misses;
    public long PayloadBytes =>
        checked(
            512L
            + Parent.Candidates.Length * 48L
            + 45L * 16
            + (hits.Length + misses.Length) * (64L + 45L * 16)
        );
    public bool WasApproximate => hits.Length != 0 && hits[0].Summary.WasApproximate;
    public static ReadOnlySpan<byte> NumericProfile => "mixed-fma-v1"u8;

    internal ObservationBundle(
        PublicState state,
        ExactAnalysis parent,
        HitObservation[] hits,
        MissObservation[] misses,
        int logicalParentCountMemoNodes = 0,
        int positiveNodeCount = 0,
        bool usesWideLogicalCount = false
    )
    {
        key = PosteriorKey.From(state);
        LogicalParentCountMemoNodes = logicalParentCountMemoNodes;
        PositiveNodeCount = positiveNodeCount;
        UsesWideLogicalCount = usesWideLogicalCount;
        Parent = parent;
        this.hits = hits;
        this.misses = misses;
    }

    public bool Matches(PublicState state) => key == PosteriorKey.From(state);
}
