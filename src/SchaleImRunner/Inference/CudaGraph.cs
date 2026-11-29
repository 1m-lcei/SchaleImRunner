namespace SchaleImRunner.Inference;

public readonly record struct CudaRootSpec(int R0, int R1, int R2)
{
    internal int Packed => R0 | (R1 << 6) | (R2 << 12);
}

/// <summary>Immutable root-local CSR; nodes increase by scan layer, with one terminal at layer 45.</summary>
public sealed class CudaGraph
{
    private readonly int[] nodeOffsets,
        to,
        placement,
        outgoingFrom;
    private readonly int[] incomingOffsets,
        from,
        incomingPlacement;
    private readonly int[] layerOffsets,
        placementOffsets,
        placementEdgeIds;
    private readonly ulong[] placementMasks;
    private readonly byte[] placementKinds;
    public CudaRootSpec RootSpec { get; }
    public const int Root = 0;
    public int Terminal => NodeCount - 1;
    public int NodeCount => nodeOffsets.Length - 1;
    public int EdgeCount => to.Length;
    public int PlacementCount => placementMasks.Length;
    public UInt128 Total { get; }
    public UInt128 MaxCertifiedInteger { get; }
    public bool IsDoubleExact => MaxCertifiedInteger <= (UInt128)1 << 53;
    public ReadOnlySpan<int> NodeOffsets => nodeOffsets;
    public ReadOnlySpan<int> OutgoingOffsets => nodeOffsets;
    public ReadOnlySpan<int> To => to;
    public ReadOnlySpan<int> Placement => placement;
    public ReadOnlySpan<int> OutgoingFrom => outgoingFrom;
    public ReadOnlySpan<int> IncomingOffsets => incomingOffsets;
    public ReadOnlySpan<int> From => from;
    public ReadOnlySpan<int> IncomingPlacement => incomingPlacement;
    public ReadOnlySpan<int> LayerOffsets => layerOffsets;
    public ReadOnlySpan<int> PlacementOffsets => placementOffsets;
    public ReadOnlySpan<int> PlacementEdgeIds => placementEdgeIds;
    public ReadOnlySpan<ulong> PlacementMasks => placementMasks;
    public ReadOnlySpan<byte> PlacementKinds => placementKinds;

    /// <summary>Owned graph arrays and headers; shared geometry is charged by the catalog.</summary>
    public long RetainedBytes =>
        checked(
            4096L
            + (long)(NodeCount + 1) * 8
            + (long)EdgeCount * 20
            + (long)placementEdgeIds.Length * 4
            + (long)placementOffsets.Length * 4
        );

    internal CudaGraph(
        CudaRootSpec rootSpec,
        int[] nodeOffsets,
        int[] to,
        int[] placement,
        int[] outgoingFrom,
        int[] incomingOffsets,
        int[] from,
        int[] incomingPlacement,
        int[] layerOffsets,
        int[] placementOffsets,
        int[] placementEdgeIds,
        ulong[] placementMasks,
        byte[] placementKinds,
        UInt128 total,
        UInt128 maxCertifiedInteger
    )
    {
        RootSpec = rootSpec;
        this.nodeOffsets = nodeOffsets;
        this.to = to;
        this.placement = placement;
        this.outgoingFrom = outgoingFrom;
        this.incomingOffsets = incomingOffsets;
        this.from = from;
        this.incomingPlacement = incomingPlacement;
        this.layerOffsets = layerOffsets;
        this.placementOffsets = placementOffsets;
        this.placementEdgeIds = placementEdgeIds;
        this.placementMasks = placementMasks;
        this.placementKinds = placementKinds;
        Total = total;
        MaxCertifiedInteger = maxCertifiedInteger;
    }
}
