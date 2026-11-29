using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Cuda")]
public class CudaGraphTests
{
    [Test]
    public async Task CertificateSupportsWideCounts()
    {
        var preset = new Preset("wide-certificate"u8, new(1, 1, 0), new(1, 1, 0), new(1, 1, 0));
        var catalog = new CudaGraphCatalog(preset, [new(15, 15, 15)]);
        await Assert.That(catalog.Graphs[0].Total).IsEqualTo(UInt128.Parse("53494979785374631680"));
        await Assert.That(catalog.Graphs[0].IsDoubleExact).IsFalse();
    }

    [Test]
    public async Task CertificateRejectsCorruptedCompactEdgesAndSourceCounts()
    {
        var preset = new Preset("certificate"u8, new(1, 1, 0), new(1, 1, 0), new(1, 1, 0));
        var builder = new TypedGraph.Builder(new(preset), 10, 10, 1L << 30, default);
        builder.Suffix.Add(2);
        builder.Suffix.Add(3);
        int[] offsets = [0, 2, 4, 4];
        int[] to = [1, 2, 2, 2];
        int[] placement = [-1, -1, -1, -1];
        int[] ordered = [2, 1, 0];
        UInt128 Certify() =>
            CudaGraphCatalog.Certify(offsets, to, placement, ordered, builder, 0, default);
        await Assert.That(Certify()).IsEqualTo((UInt128)3);
        to[0] = 2;
        await Assert.That(Certify).Throws<ArithmeticException>();
        to[0] = 1;
        builder.Suffix[1] = 1;
        await Assert.That(Certify).Throws<ArithmeticException>();
    }

    [Test]
    public async Task SharedFourteenRootsMatchIndependentFullBoardTotals()
    {
        var catalog = CudaGraphCatalog.CreateDefault();
        ulong[] totals =
        [
            594212329154,
            679155029496,
            1766406297420,
            489745578094,
            1370069106590,
            281175576526,
            473148343382,
            1135458174498,
            446710624706,
            1147909546422,
            2037308151326,
            259112824431,
            729930796190,
            1361335421122,
        ];
        await Assert.That(catalog.Graphs.Length).IsEqualTo(14);
        await Assert.That(catalog.RetainedBytes <= 512L << 20).IsTrue();
        await Assert.That(catalog.PeakEstimatedBytes <= 1L << 30).IsTrue();
        int independentNodes = 0;
        for (int i = 0; i < totals.Length; i++)
        {
            var graph = catalog.Graphs[i];
            independentNodes += graph.NodeCount;
            await Assert.That(graph.Total).IsEqualTo((UInt128)totals[i]);
            await Assert.That(graph.IsDoubleExact).IsTrue();
            await Assert.That(ReferenceEquals(catalog.Get(graph.RootSpec), graph)).IsTrue();
        }
        await Assert.That(catalog.SharedNodeCount < independentNodes).IsTrue();
    }

    [Test]
    public async Task CompactViewsAndBothCsrDirectionsMatchIndependentTypedEnumeration()
    {
        ulong available = Cells.Rectangle(0, 0, 2, 3);
        var preset = new Preset("typed-cuda"u8, new(1, 2, 0), new(1, 2, 0), new(1, 1, 0));
        CudaRootSpec[] roots = [new(1, 1, 0), new(2, 0, 0), new(0, 0, 2), new(0, 0, 0)];
        var catalog = new CudaGraphCatalog(preset, roots, available);
        foreach (var graph in catalog.Graphs.ToArray())
        {
            var placements = catalog.Geometry.Placements.ToArray();
            var boards = Enumerate(preset, graph.RootSpec, available);
            foreach (
                ulong unknown in new[]
                {
                    available,
                    available & ~1UL,
                    available & ~Cells.Bit(10),
                    0UL,
                }
            )
            {
                var expected = new UInt128[placements.Length];
                UInt128 total = 0;
                foreach (var board in boards)
                {
                    bool legal = true;
                    foreach (var item in board)
                        legal &= (item.Mask & ~unknown) == 0;
                    if (!legal)
                        continue;
                    total++;
                    foreach (var item in board)
                        expected[Array.IndexOf(placements, item)]++;
                }
                var (Total, Masses) = Interpret(graph, unknown);
                await Assert.That(Total).IsEqualTo(total);
                await Assert.That(Masses.SequenceEqual(expected)).IsTrue();
            }
            for (int layer = 0; layer < 46; layer++)
            for (int node = graph.LayerOffsets[layer]; node < graph.LayerOffsets[layer + 1]; node++)
            for (int edge = graph.NodeOffsets[node]; edge < graph.NodeOffsets[node + 1]; edge++)
            {
                await Assert.That(graph.OutgoingFrom[edge]).IsEqualTo(node);
                await Assert.That(graph.To[edge] >= graph.LayerOffsets[layer + 1]).IsTrue();
            }
        }
    }

    [Test]
    public async Task CatalogRejectsBuildAndRetainedLimitsCancellationAndDuplicateRoots()
    {
        var preset = new Preset("cuda-limit"u8, new(1, 2, 0), new(1, 3, 0), new(1, 4, 0));
        CudaRootSpec[] roots = [new(1, 0, 0)];
        await Assert
            .That(() => new CudaGraphCatalog(preset, roots, maxStates: 1))
            .Throws<SamplerLimitException>();
        await Assert
            .That(() => new CudaGraphCatalog(preset, roots, maxRetainedBytes: 64L << 10))
            .Throws<SamplerLimitException>();
        await Assert
            .That(() => new CudaGraphCatalog(preset, roots, maxCompilerBytes: 64L << 20))
            .Throws<SamplerLimitException>();
        await Assert
            .That(() =>
                new CudaGraphCatalog(preset, roots, cancellationToken: new CancellationToken(true))
            )
            .Throws<OperationCanceledException>();
        await Assert
            .That(() => new CudaGraphCatalog(preset, [roots[0], roots[0]]))
            .Throws<ArgumentException>();
        await Assert
            .That(() => new CudaGraphCatalog(preset, [new(-1, 0, 0)]))
            .Throws<ArgumentException>();
        foreach (var invalid in new CudaRootSpec[] { new(46, 0, 0), new(20, 2, 0) })
            await Assert
                .That(() => new CudaGraphCatalog(preset, [invalid]))
                .Throws<ArgumentException>();
        var oversized = new Preset("inactive-large"u8, new(6, 10, 0), new(1, 1, 0), new(1, 1, 0));
        await Assert
            .That(() => new CudaGraphCatalog(oversized, [new(1, 0, 0)]))
            .Throws<ArgumentException>();
        await Assert
            .That(CudaGraphCatalog.Supports(new PublicState(Presets.Get("PS18"u8))))
            .IsTrue();
        await Assert.That(CudaGraphCatalog.Supports(new PublicState(preset))).IsFalse();
        var wrongGeometry = new Preset(
            "wrong-cuda-shape"u8,
            new(1, 1, 7),
            new(1, 3, 3),
            new(1, 4, 2)
        );
        await Assert.That(CudaGraphCatalog.Supports(new PublicState(wrongGeometry))).IsFalse();
        var rotated = new Preset("rotated-cuda-shape"u8, new(2, 1, 7), new(3, 1, 3), new(4, 1, 2));
        await Assert.That(CudaGraphCatalog.Supports(new PublicState(rotated))).IsTrue();
    }

    internal static (UInt128 Total, UInt128[] Masses) Interpret(CudaGraph graph, ulong unknown)
    {
        var suffix = new UInt128[graph.NodeCount];
        var prefix = new UInt128[graph.NodeCount];
        var masses = new UInt128[graph.PlacementCount];
        bool Enabled(int id) => id < 0 || (graph.PlacementMasks[id] & ~unknown) == 0;
        suffix[graph.Terminal] = 1;
        for (int node = graph.Terminal - 1; node >= 0; node--)
        for (int edge = graph.NodeOffsets[node]; edge < graph.NodeOffsets[node + 1]; edge++)
            if (Enabled(graph.Placement[edge]))
                suffix[node] = checked(suffix[node] + suffix[graph.To[edge]]);
        prefix[CudaGraph.Root] = 1;
        for (int node = 1; node < graph.NodeCount; node++)
        for (
            int incoming = graph.IncomingOffsets[node];
            incoming < graph.IncomingOffsets[node + 1];
            incoming++
        )
            if (Enabled(graph.IncomingPlacement[incoming]))
                prefix[node] = checked(prefix[node] + prefix[graph.From[incoming]]);
        if (prefix[graph.Terminal] != suffix[CudaGraph.Root])
            throw new ArithmeticException("CSR directions disagree.");
        for (int id = 0; id < graph.PlacementCount; id++)
            if (Enabled(id))
                for (
                    int slot = graph.PlacementOffsets[id];
                    slot < graph.PlacementOffsets[id + 1];
                    slot++
                )
                {
                    int edge = graph.PlacementEdgeIds[slot];
                    if (graph.Placement[edge] != id)
                        throw new ArithmeticException("Placement reverse index differs.");
                    masses[id] = checked(
                        masses[id] + prefix[graph.OutgoingFrom[edge]] * suffix[graph.To[edge]]
                    );
                }
        return (suffix[CudaGraph.Root], masses);
    }

    private static List<Placement[]> Enumerate(Preset geometry, CudaRootSpec root, ulong available)
    {
        int[] counts = [root.R0, root.R1, root.R2];
        var candidates = new List<Placement>[3];
        for (int kind = 0; kind < 3; kind++)
        {
            candidates[kind] = [];
            var masks = new HashSet<ulong>();
            var shape = geometry.Kinds[kind];
            for (int rotation = 0; rotation < 2; rotation++)
            {
                int height = rotation == 0 ? shape.Height : shape.Width;
                int width = rotation == 0 ? shape.Width : shape.Height;
                for (int row = 0; row + height <= 5; row++)
                for (int column = 0; column + width <= 9; column++)
                {
                    ulong mask = 0;
                    for (int r = row; r < row + height; r++)
                    for (int c = column; c < column + width; c++)
                        mask |= 1UL << (r * 9 + c);
                    if ((mask & ~available) == 0 && masks.Add(mask))
                        candidates[kind].Add(new(kind, mask));
                }
            }
        }
        var result = new List<Placement[]>();
        var board = new List<Placement>();
        void Visit(int kind, int left, int start, ulong occupied)
        {
            if (left == 0)
            {
                if (kind == 2)
                    result.Add(board.ToArray());
                else
                    Visit(kind + 1, counts[kind + 1], 0, occupied);
                return;
            }
            for (int i = start; i < candidates[kind].Count; i++)
            {
                var item = candidates[kind][i];
                if ((occupied & item.Mask) != 0)
                    continue;
                board.Add(item);
                Visit(kind, left - 1, i + 1, occupied | item.Mask);
                board.RemoveAt(board.Count - 1);
            }
        }
        Visit(0, counts[0], 0, 0);
        return result;
    }
}
