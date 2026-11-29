using System.Buffers.Binary;
using System.Security.Cryptography;
using SchaleImRunner.Cuda;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Cuda")]
public class CudaNativeTests
{
    private static readonly ulong[] UnknownMasks =
    [
        Cells.All,
        Cells.All & ~127UL,
        Cells.All & ~(127UL << 18),
    ];

    [Test]
    public void FortyTwoResearchRequestsMatchCpuUInt128FeaturesAndIndependentParent()
    {
        using var device = OpenDevice();
        var catalog = CudaGraphCatalog.CreateDefault();
        using var arena = new WorkerArena();
        ulong requests = 0;
        foreach (var graph in catalog.Graphs)
        {
            using var view = device.Upload(graph, 4L << 30);
            var root = graph.RootSpec;
            var preset = new Preset(
                "cuda-42-root"u8,
                new(1, 2, root.R0),
                new(1, 3, root.R1),
                new(1, 4, root.R2)
            );
            foreach (ulong unknown in UnknownMasks)
            {
                var state = new PublicState(preset, Cells.All & ~unknown);
                var actual = device.Evaluate(view, unknown, ++requests);
                var expected = Interpret(graph, unknown);
                var parent = ExactKernel.Analyze(state, arena);
                Check(actual.Total == expected.Total && actual.Total == parent.Total, "Total");
                Check(actual.Flags == 0 && actual.Epoch == requests, "Epoch/flags");
                Equal(actual.Masses, expected.Masses, "Masses");
                Equal(actual.Hits, expected.Hits, "Hits");
                Equal(actual.HitRows, expected.HitRows, "HitRows");
                Equal(actual.MissRows, expected.MissRows, "MissRows");
                Equal(actual.Hits, parent.Hits, "Independent parent H");
                for (int p = 0; p < graph.PlacementCount; p++)
                {
                    UInt128 mass = 0;
                    var placement = new Placement(graph.PlacementKinds[p], graph.PlacementMasks[p]);
                    foreach (var candidate in parent.Candidates)
                        if (candidate.Placement == placement)
                            mass = candidate.Mass;
                    Check(actual.Masses[p] == mass, "Independent parent M");
                }
            }
        }
        Check(requests == 42, "42 requests");
    }

    [Test]
    public void NativeCapacityRejectionAndCancellationDrainLeaveTheResidentGraphReusable()
    {
        using var device = OpenDevice();
        var catalog = CudaGraphCatalog.CreateDefault();
        var graph = catalog.Get(new(6, 4, 2));
        try
        {
            using var rejected = device.Upload(graph, CudaExactDevice.EstimateBytes(graph) - 1);
            throw new Exception("Expected a pre-execution capacity rejection.");
        }
        catch (CudaCapacityException) { }
        using var view = device.Upload(graph, 4L << 30);
        var initial = device.Evaluate(view, Cells.All, 91);
        Check(initial.Total == 1_361_335_421_122 && initial.Flags == 0, "Initial native PS17");
        using var canceled = new CancellationTokenSource();
        canceled.CancelAfter(TimeSpan.FromMilliseconds(1));
        try
        {
            device.Evaluate(view, Cells.All & ~127UL, 92, canceled.Token);
            throw new Exception("Expected cancellation during the native request.");
        }
        catch (OperationCanceledException) { }
        var reused = device.Evaluate(view, Cells.All, 93);
        Check(
            reused.Total == initial.Total && reused.Epoch == 93 && reused.Flags == 0,
            "Reuse after cancellation"
        );
        Check(Digest(reused) == Digest(initial), "All values after cancellation");
    }

    private static CudaExactDevice OpenDevice()
    {
        try
        {
            return new();
        }
        catch (CudaUnavailableException error)
        {
            Skip.Test(error.Message);
            throw;
        }
    }

    private sealed record CpuValues(
        UInt128 Total,
        UInt128[] Masses,
        UInt128[] Hits,
        UInt128[] HitRows,
        UInt128[] MissRows
    );

    // This scalar per-cell oracle scatters prefix values; the device uses incoming CSR and eight-cell tiles.
    private static CpuValues Interpret(CudaGraph graph, ulong unknown)
    {
        int count = graph.NodeCount,
            placements = graph.PlacementCount;
        var suffix = new UInt128[count];
        var prefix = new UInt128[count];
        var masses = new UInt128[placements];
        var hits = new UInt128[45];
        var joints = new UInt128[placements * 45];
        var misses = new UInt128[45 * 45];
        var enabled = new bool[placements];
        for (int p = 0; p < placements; p++)
            enabled[p] = (graph.PlacementMasks[p] & unknown) == graph.PlacementMasks[p];
        suffix[graph.Terminal] = 1;
        for (int node = count - 2; node >= 0; node--)
        for (int e = graph.NodeOffsets[node]; e < graph.NodeOffsets[node + 1]; e++)
            if (graph.Placement[e] < 0 || enabled[graph.Placement[e]])
                suffix[node] = checked(suffix[node] + suffix[graph.To[e]]);
        prefix[CudaGraph.Root] = 1;
        for (int node = 0; node < count; node++)
        {
            if (prefix[node] == 0 || suffix[node] == 0)
                continue;
            for (int e = graph.NodeOffsets[node]; e < graph.NodeOffsets[node + 1]; e++)
            {
                int p = graph.Placement[e],
                    child = graph.To[e];
                if ((p >= 0 && !enabled[p]) || suffix[child] == 0)
                    continue;
                prefix[child] = checked(prefix[child] + prefix[node]);
                if (p >= 0)
                    masses[p] = checked(masses[p] + checked(prefix[node] * suffix[child]));
            }
        }
        var before = new UInt128[count];
        var after = new UInt128[count];
        for (int cell = 0; cell < 45; cell++)
        {
            if ((unknown & (1UL << cell)) == 0)
                continue;
            Array.Clear(before);
            Array.Clear(after);
            for (int node = count - 2; node >= 0; node--)
            {
                if (suffix[node] == 0)
                    continue;
                for (int e = graph.NodeOffsets[node]; e < graph.NodeOffsets[node + 1]; e++)
                {
                    int p = graph.Placement[e],
                        child = graph.To[e];
                    if ((p >= 0 && !enabled[p]) || suffix[child] == 0)
                        continue;
                    after[node] = checked(after[node] + after[child]);
                    if (p >= 0 && (graph.PlacementMasks[p] & (1UL << cell)) != 0)
                        after[node] = checked(after[node] + suffix[child]);
                }
            }
            for (int node = 0; node < count; node++)
            {
                if (prefix[node] == 0 || suffix[node] == 0)
                    continue;
                for (int e = graph.NodeOffsets[node]; e < graph.NodeOffsets[node + 1]; e++)
                {
                    int p = graph.Placement[e],
                        child = graph.To[e];
                    if ((p >= 0 && !enabled[p]) || suffix[child] == 0)
                        continue;
                    before[child] = checked(before[child] + before[node]);
                    if (p >= 0)
                    {
                        int index = p * 45 + cell;
                        joints[index] = checked(
                            joints[index]
                            + checked(before[node] * suffix[child])
                            + checked(prefix[node] * after[child])
                        );
                        if ((graph.PlacementMasks[p] & (1UL << cell)) != 0)
                            before[child] = checked(before[child] + prefix[node]);
                    }
                }
            }
            for (int p = 0; p < placements; p++)
                if ((graph.PlacementMasks[p] & (1UL << cell)) != 0)
                    hits[cell] = checked(hits[cell] + masses[p]);
        }
        UInt128 total = suffix[CudaGraph.Root];
        for (int observation = 0; observation < 45; observation++)
        {
            if (hits[observation] == total)
                continue;
            for (int cell = 0; cell < 45; cell++)
            {
                UInt128 value = hits[cell];
                for (int p = 0; p < placements; p++)
                {
                    if ((graph.PlacementMasks[p] & (1UL << observation)) == 0)
                        continue;
                    value = checked(value - joints[p * 45 + cell]);
                    if ((graph.PlacementMasks[p] & (1UL << cell)) != 0)
                        value = checked(value - masses[p]);
                }
                misses[observation * 45 + cell] = value;
            }
        }
        return new(total, masses, hits, joints, misses);
    }

    private static void Equal(
        ReadOnlySpan<ulong> actual,
        ReadOnlySpan<UInt128> expected,
        string label
    )
    {
        Check(actual.Length == expected.Length, label + " length");
        for (int i = 0; i < actual.Length; i++)
            Check(actual[i] == expected[i], label + " index " + i);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("CUDA acceptance mismatch: " + message);
    }

    private static string Digest(CudaExactValues values)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, values.Total);
        hash.AppendData(bytes);
        Append(values.Masses);
        Append(values.Hits);
        Append(values.HitRows);
        Append(values.MissRows);
        return Convert.ToHexString(hash.GetHashAndReset());
        void Append(ReadOnlySpan<ulong> row)
        {
            Span<byte> word = stackalloc byte[8];
            foreach (ulong value in row)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(word, value);
                hash.AppendData(word);
            }
        }
    }
}
