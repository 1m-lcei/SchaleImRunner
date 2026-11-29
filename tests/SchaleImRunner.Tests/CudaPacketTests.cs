using SchaleImRunner.Cuda;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Cuda")]
public class CudaPacketTests
{
    [Test]
    public void ExactTypedCpuRowsBindWithOwnedArraysAndEligibilityMetadata()
    {
        var fixture = Create(typed: true);
        using var arena = new WorkerArena();
        var kernel = new ObservationKernel();
        ObservationEligibility eligibility = ObservationKernel.AnalyzeEligibility(fixture.State, arena);
        ObservationBundle expected = kernel.Evaluate(fixture.State, arena);
        var bound = CudaPacket.Bind(
            fixture.State,
            fixture.Graph,
            fixture.Data.Values(),
            42,
            eligibility
        );
        Check(
            bound.Matches(fixture.State) && !bound.WasApproximate,
            "CUDA packet lost its exact public-state binding."
        );
        Check(
            bound.Parent.Total == expected.Parent.Total
                && bound.Parent.G == expected.Parent.G
                && bound.Parent.W == expected.Parent.W
                && bound.Parent.Hits.SequenceEqual(expected.Parent.Hits)
                && bound.Parent.Candidates.SequenceEqual(expected.Parent.Candidates),
            "Typed parent aggregate differs from CPU."
        );
        Check(
            bound.LogicalParentCountMemoNodes == eligibility.MemoNodes
                && bound.PositiveNodeCount == eligibility.PositiveNodes
                && bound.UsesWideLogicalCount == eligibility.UsesWideLogicalCount,
            "Eligibility metadata was discarded."
        );
        Check(
            bound.HitChildren.Length == expected.HitChildren.Length
                && bound.MissChildren.Length == expected.MissChildren.Length,
            "CUDA bundle changed requested child presence."
        );
        for (int i = 0; i < bound.HitChildren.Length; i++)
        {
            var actual = bound.HitChildren[i];
            var cpu = expected.HitChildren[i];
            Check(
                actual.Placement == cpu.Placement
                    && actual.Summary.Total == cpu.Summary.Total
                    && actual.Summary.Hits.SequenceEqual(cpu.Summary.Hits)
                    && actual.Summary.BestHit == cpu.Summary.BestHit,
                "Typed hit child differs from CPU."
            );
        }
        for (int i = 0; i < bound.MissChildren.Length; i++)
        {
            var actual = bound.MissChildren[i];
            var cpu = expected.MissChildren[i];
            Check(
                actual.Cell == cpu.Cell
                    && actual.Summary.Total == cpu.Summary.Total
                    && actual.Summary.Hits.SequenceEqual(cpu.Summary.Hits)
                    && actual.Summary.BestHit == cpu.Summary.BestHit,
                "Miss child differs from CPU."
            );
        }
        UInt128 saved = bound.Parent.Hits[0];
        var childRow = bound.HitChildren[0].Summary.Hits.ToArray();
        Array.Fill(fixture.Data.Masses, ulong.MaxValue);
        Array.Fill(fixture.Data.Hits, ulong.MaxValue);
        Array.Fill(fixture.Data.HitRows, ulong.MaxValue);
        Array.Fill(fixture.Data.MissRows, ulong.MaxValue);
        Check(
            bound.Parent.Hits[0] == saved
                && bound.HitChildren[0].Summary.Hits.SequenceEqual(childRow),
            "Bound bundle retained raw device arrays."
        );
    }

    [Test]
    public void EpochFlagsLengthsAndAggregateCorruptionFailAsDeviceErrors()
    {
        var fixture = Create(typed: true);
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, fixture.Data.Values(epoch: 43), 42)
        );
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, fixture.Data.Values(flags: 1), 42)
        );
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(
                fixture.State,
                fixture.Graph,
                new(
                    [fixture.Data.Total, 42, 0],
                    [],
                    fixture.Data.Hits,
                    fixture.Data.HitRows,
                    fixture.Data.MissRows
                ),
                42
            )
        );
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, fixture.Data.Values(total: 0), 42)
        );
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(
                fixture.State,
                fixture.Graph,
                fixture.Data.Values(total: (ulong)fixture.Graph.Total + 1),
                42
            )
        );
        int positive = Array.FindIndex(fixture.Data.Masses, m => m != 0);
        int disabled = -1;
        for (int p = 0; p < fixture.Graph.PlacementCount; p++)
            if ((fixture.Graph.PlacementMasks[p] & ~fixture.State.Unknown) != 0)
            {
                disabled = p;
                break;
            }
        Check(disabled >= 0, "Disabled placement fixture is missing.");
        var badMass = fixture.Data.Copy();
        badMass.Masses[positive]++;
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, badMass.Values(), 42)
        );
        var disabledMass = fixture.Data.Copy();
        disabledMass.Masses[disabled] = 1;
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, disabledMass.Values(), 42)
        );
        var badHits = fixture.Data.Copy();
        badHits.Hits[0]++;
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, badHits.Values(), 42)
        );
        var recoveredHit = fixture.Data.Copy();
        int own = Cells.First(fixture.Graph.PlacementMasks[positive]);
        recoveredHit.HitRows[positive * 45 + own] = 1;
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, recoveredHit.Values(), 42)
        );
        var disabledRow = fixture.Data.Copy();
        disabledRow.HitRows[disabled * 45] = 1;
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, disabledRow.Values(), 42)
        );
        var badMiss = fixture.Data.Copy();
        badMiss.MissRows[0] = 1;
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, badMiss.Values(), 42)
        );
    }

    [Test]
    public void ImpossibleAndUnrequestedMissesRemainDistinct()
    {
        var fixture = Create(typed: false, fillLine: true);
        var packet = CudaPacket.Bind(fixture.State, fixture.Graph, fixture.Data.Values(), 42);
        Check(
            packet.MissChildren.IsEmpty,
            "Impossible or unrequested misses became bundle children."
        );
        Check(
            fixture.Data.Hits[0] == fixture.Data.Total && fixture.Data.MissRows[0] == 0,
            "Impossible miss fixture is not zero."
        );
        Check(
            fixture.Data.MissRows[44 * 45] == fixture.Data.Hits[0]
                && fixture.Data.MissRows[44 * 45] != 0,
            "Unrequested miss must retain its fully computed parent row."
        );
        var impossible = fixture.Data.Copy();
        impossible.MissRows[1] = 1;
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, impossible.Values(), 42)
        );
        var unrequested = fixture.Data.Copy();
        Array.Clear(unrequested.MissRows, 44 * 45, 45);
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(fixture.State, fixture.Graph, unrequested.Values(), 42)
        );
    }

    [Test]
    public void CallerGeometryAndApproximateRoutesAreRejectedAndExactParentsMustMatch()
    {
        var fixture = Create(typed: true);
        using var arena = new WorkerArena();
        var eligibility = ObservationKernel.AnalyzeEligibility(fixture.State, arena);
        Reject<ArgumentException>(() =>
            CudaPacket.Bind(
                fixture.State,
                fixture.Graph,
                fixture.Data.Values(),
                42,
                eligibility with
                {
                    IsExact = false,
                }
            )
        );
        var wrongCounts = new PublicState(
            new Preset("wrong-counts"u8, new(1, 2, 2), new(1, 2, 0), new(1, 1, 0)),
            fixture.State.Opened
        );
        Reject<ArgumentException>(() =>
            CudaPacket.Bind(wrongCounts, fixture.Graph, fixture.Data.Values(), 42)
        );
        var wrongShape = new PublicState(
            new Preset("wrong-shape"u8, new(1, 3, 1), new(1, 2, 1), new(1, 1, 0)),
            fixture.State.Opened
        );
        Reject<ArgumentException>(() =>
            CudaPacket.Bind(wrongShape, fixture.Graph, fixture.Data.Values(), 42)
        );
        byte[] kinds = fixture.Graph.PlacementKinds.ToArray();
        kinds[0] = 1;
        Reject<ArgumentException>(() =>
            CudaPacket.Bind(
                fixture.State,
                CloneGraph(fixture.Graph, kinds: kinds),
                fixture.Data.Values(),
                42
            )
        );
        Reject<ArgumentException>(() =>
            CudaPacket.Bind(
                fixture.State,
                CloneGraph(fixture.Graph, certificate: ((UInt128)1 << 53) + 1),
                fixture.Data.Values(),
                42
            )
        );
        ExactAnalysis parent = eligibility.Parent;
        var wrongParent = new ExactAnalysis(
            parent.Total + 1,
            parent.Candidates.ToArray(),
            parent.Hits.ToArray(),
            parent.W,
            parent.G
        );
        Reject<CudaExecutionException>(() =>
            CudaPacket.Bind(
                fixture.State,
                fixture.Graph,
                fixture.Data.Values(),
                42,
                eligibility with
                {
                    Parent = wrongParent,
                }
            )
        );
        var mixedParent = new ExactAnalysis(
            (UInt128)uint.MaxValue + 1,
            parent.Candidates.ToArray(),
            parent.Hits.ToArray(),
            parent.W,
            parent.G
        );
        Reject<ArgumentException>(() =>
            CudaPacket.Bind(
                fixture.State,
                fixture.Graph,
                fixture.Data.Values(),
                42,
                new(mixedParent, 1, 1, false, true)
            )
        );
    }

    private sealed class Data(
        ulong total,
        ulong[] masses,
        ulong[] hits,
        ulong[] hitRows,
        ulong[] missRows
    )
    {
        public ulong Total { get; } = total;
        public ulong[] Masses { get; } = masses;
        public ulong[] Hits { get; } = hits;
        public ulong[] HitRows { get; } = hitRows;
        public ulong[] MissRows { get; } = missRows;

        public CudaExactValues Values(ulong epoch = 42, uint flags = 0, ulong? total = null) =>
            new([total ?? Total, epoch, flags], Masses, Hits, HitRows, MissRows);

        public Data Copy() =>
            new(Total, Masses.ToArray(), Hits.ToArray(), HitRows.ToArray(), MissRows.ToArray());
    }

    private static (PublicState State, CudaGraph Graph, Data Data) Create(
        bool typed,
        bool fillLine = false
    )
    {
        var preset = new Preset(
            "packet"u8,
            new(1, 2, typed ? 1 : 2),
            new(1, 2, typed ? 1 : 0),
            new(1, 1, 0)
        );
        ulong region = fillLine ? Cells.Rectangle(0, 0, 1, 4) : Cells.Rectangle(0, 0, 2, 3);
        var state = new PublicState(preset, Cells.All & ~region);
        var geometry = new Preset("packet-geometry"u8, new(1, 2, 0), new(1, 2, 0), new(1, 1, 0));
        var graph = new CudaGraphCatalog(
            geometry,
            [new(typed ? 1 : 2, typed ? 1 : 0, 0)],
            region
        ).Graphs[0];
        var inference = new ReferenceInference(preset);
        var parent = inference.Analyze(state);
        var masses = new ulong[graph.PlacementCount];
        var hits = new ulong[45];
        var hitRows = new ulong[graph.PlacementCount * 45];
        var missRows = new ulong[45 * 45];
        for (int c = 0; c < 45; c++)
            hits[c] = (ulong)parent.Hits[c];
        for (int p = 0; p < graph.PlacementCount; p++)
        {
            var placement = new Placement(graph.PlacementKinds[p], graph.PlacementMasks[p]);
            foreach (var candidate in parent.Candidates)
                if (candidate.Placement == placement)
                    masses[p] = (ulong)candidate.Mass;
            if (masses[p] == 0)
                continue;
            var child = inference.Analyze(state.Observe(Cells.First(placement.Mask), placement));
            for (int c = 0; c < 45; c++)
                hitRows[p * 45 + c] = (ulong)child.Hits[c];
        }
        for (int a = 0; a < 45; a++)
        {
            if (parent.Hits[a] == parent.Total)
                continue;
            if (parent.Hits[a] == 0)
                for (int c = 0; c < 45; c++)
                    missRows[a * 45 + c] = hits[c];
            else
            {
                var child = inference.Analyze(state.Observe(a, null));
                for (int c = 0; c < 45; c++)
                    missRows[a * 45 + c] = (ulong)child.Hits[c];
            }
        }
        return (state, graph, new((ulong)parent.Total, masses, hits, hitRows, missRows));
    }

    private static CudaGraph CloneGraph(
        CudaGraph source,
        byte[]? kinds = null,
        UInt128? certificate = null
    ) =>
        new(
            source.RootSpec,
            source.NodeOffsets.ToArray(),
            source.To.ToArray(),
            source.Placement.ToArray(),
            source.OutgoingFrom.ToArray(),
            source.IncomingOffsets.ToArray(),
            source.From.ToArray(),
            source.IncomingPlacement.ToArray(),
            source.LayerOffsets.ToArray(),
            source.PlacementOffsets.ToArray(),
            source.PlacementEdgeIds.ToArray(),
            source.PlacementMasks.ToArray(),
            kinds ?? source.PlacementKinds.ToArray(),
            source.Total,
            certificate ?? source.MaxCertifiedInteger
        );

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
