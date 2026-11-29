using System.Runtime.CompilerServices;
using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

public sealed class GeometryCatalog
{
    private static readonly ConditionalWeakTable<Preset, Lazy<GeometryCatalog>> shared = new();

    internal static GeometryCatalog Shared(Preset preset) =>
        shared.GetValue(preset, static value => new Lazy<GeometryCatalog>(() => new(value))).Value;

    private readonly Placement[] placements;
    private readonly ulong[] scanMasks;
    private readonly int[][] anchored;
    private readonly int[][] policyAnchored;
    public Preset Preset { get; }
    public ReadOnlySpan<Placement> Placements => placements;
    public ReadOnlySpan<ulong> ScanMasks => scanMasks;

    public ReadOnlySpan<int> AtAnchor(int position) => anchored[position];

    internal ReadOnlySpan<int> AtPolicyAnchor(int position) => policyAnchored[position];

    public GeometryCatalog(Preset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Preset = preset;
        var items = new List<Placement>();
        for (int kind = 0; kind < preset.Kinds.Length; kind++)
        {
            var shape = preset.Kinds[kind];
            foreach (ulong mask in Cells.Placements(shape.Height, shape.Width))
                items.Add(new(kind, mask));
        }
        placements = items.ToArray();
        scanMasks = new ulong[placements.Length];
        var anchors = new List<int>[Cells.Count];
        for (int position = 0; position < Cells.Count; position++)
            anchors[position] = [];
        for (int id = 0; id < placements.Length; id++)
        {
            ulong scan = ToScan(placements[id].Mask);
            scanMasks[id] = scan;
            anchors[System.Numerics.BitOperations.TrailingZeroCount(scan)].Add(id);
        }
        anchored = new int[Cells.Count][];
        policyAnchored = new int[Cells.Count][];
        for (int position = 0; position < Cells.Count; position++)
        {
            anchored[position] = anchors[position].ToArray();
            anchors[position]
                .Sort(
                    (a, b) =>
                    {
                        var pa = placements[a];
                        var pb = placements[b];
                        int kind = pa.Kind.CompareTo(pb.Kind);
                        return kind != 0 ? kind : Orientation(pa).CompareTo(Orientation(pb));
                    }
                );
            policyAnchored[position] = anchors[position].ToArray();
        }
    }

    private int Orientation(Placement p)
    {
        int first = Cells.First(p.Mask),
            last = 63 - System.Numerics.BitOperations.LeadingZeroCount(p.Mask);
        return last / Cells.Columns - first / Cells.Columns + 1 == Preset.Kinds[p.Kind].Height
            ? 0
            : 1;
    }

    internal static ulong ToScan(ulong mask)
    {
        ulong result = 0;
        for (int row = 0; row < Cells.Rows; row++)
        for (int column = 0; column < Cells.Columns; column++)
            if ((mask & (1UL << (row * Cells.Columns + column))) != 0)
                result |= 1UL << (column * Cells.Rows + row);
        return result;
    }
}
