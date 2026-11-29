using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Cuda;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Cuda")]
public class CudaTriageTests
{
    [Test]
    public async Task SmallMixedAndIntegerRequestsFinishInOneCpuSliceWithoutCudaInitialization()
    {
        using var resources = new RunResources();
        await using var scheduler = new CpuScheduler(1);
        await using var owner = new CudaOwner(
            resources,
            scheduler,
            NullLogger.Instance,
            TimeProvider.System,
            4L << 30,
            () => throw new InvalidOperationException("Small request initialized CUDA."),
            _ => throw new InvalidOperationException("Small request built the GPU catalog.")
        );
        var kernel = new ObservationKernel();
        using var arena = new WorkerArena();
        foreach (ulong opened in new[] { 31UL, 63UL, 127UL })
        {
            var state = new PublicState(Presets.Get("PS18"u8), opened);
            var actual =
                await owner.TryEvaluateAsync(state)
                ?? throw new InvalidOperationException("CPU selection was discarded.");
            var expected = kernel.Evaluate(state, arena);
            Same(actual, expected);
        }
        var snapshot = owner.Snapshot;
        if (
            snapshot.CpuSelections != 3
            || snapshot.Executions != 0
            || snapshot.Uploads != 0
            || snapshot.CatalogBuilds != 0
            || snapshot.HostReservedBytes != 0
            || scheduler.Snapshot.CompletedSlices != 3
            || resources.Snapshot.ReservedBytes != 0
        )
            throw new InvalidOperationException(
                "Triage repeated preflight, touched CUDA, or leaked a reservation."
            );
    }

    [Test]
    public void BoundaryUsesPublicGraphSizeAndCpuBranchRetainsNoGpuSnapshot()
    {
        var state = new PublicState(Presets.Get("PS18"u8), 63UL);
        var kernel = new ObservationKernel();
        using var arena = new WorkerArena();
        var expected = kernel.Evaluate(state, arena);
        int nodes = expected.PositiveNodeCount;
        var atBoundary = ObservationKernel.PrepareCuda(state, arena, nodes, default);
        if (atBoundary is not CudaPreparation.Mixed)
            throw new InvalidOperationException("GPU boundary is not inclusive.");
        var belowBoundary = ObservationKernel.PrepareCuda(state, arena, nodes + 1, default);
        if (belowBoundary is not CudaPreparation.Cpu)
            throw new InvalidOperationException("CPU branch retained a GPU snapshot.");
        Same(((CudaPreparation.Cpu)belowBoundary).Bundle, expected);
    }

    [Test]
    public void IntegerPreparationDistinguishesExactGpuFromCpuCompletion()
    {
        var state = new PublicState(Presets.Get("PS18"u8), 127UL);
        var kernel = new ObservationKernel();
        using var arena = new WorkerArena();
        var expected = kernel.Evaluate(state, arena);
        if (expected.WasApproximate)
            throw new InvalidOperationException("Fixture no longer uses exact integer children.");
        var exact = ObservationKernel.PrepareCuda(state, arena, token: default);
        if (exact is not CudaPreparation.Exact || !exact.Eligibility.IsExact)
            throw new InvalidOperationException("Exact GPU preparation lost its precision gate.");
        var cpu = ObservationKernel.PrepareCuda(state, arena, int.MaxValue, default);
        if (cpu is not CudaPreparation.Cpu completed)
            throw new InvalidOperationException(
                "Integer triage did not complete on the existing graph."
            );
        Same(completed.Bundle, expected);
    }

    private static void Same(ObservationBundle actual, ObservationBundle expected)
    {
        if (
            !actual.Parent.Candidates.SequenceEqual(expected.Parent.Candidates)
            || !actual.Parent.Hits.SequenceEqual(expected.Parent.Hits)
            || actual.Parent.Total != expected.Parent.Total
            || actual.Parent.G != expected.Parent.G
            || actual.Parent.W != expected.Parent.W
            || actual.WasApproximate != expected.WasApproximate
            || actual.PositiveNodeCount != expected.PositiveNodeCount
            || actual.LogicalParentCountMemoNodes != expected.LogicalParentCountMemoNodes
            || actual.UsesWideLogicalCount != expected.UsesWideLogicalCount
            || actual.HitChildren.Length != expected.HitChildren.Length
            || actual.MissChildren.Length != expected.MissChildren.Length
        )
            throw new InvalidOperationException("Triage changed the numeric contract.");
        for (int i = 0; i < actual.HitChildren.Length; i++)
        {
            if (actual.HitChildren[i].Placement != expected.HitChildren[i].Placement)
                throw new InvalidOperationException("Triage changed a typed hit.");
            Same(actual.HitChildren[i].Summary, expected.HitChildren[i].Summary);
        }
        for (int i = 0; i < actual.MissChildren.Length; i++)
        {
            if (actual.MissChildren[i].Cell != expected.MissChildren[i].Cell)
                throw new InvalidOperationException("Triage changed a miss.");
            Same(actual.MissChildren[i].Summary, expected.MissChildren[i].Summary);
        }
    }

    private static void Same(ChildSummary actual, ChildSummary expected)
    {
        if (
            actual.Total != expected.Total
            || actual.W != expected.W
            || actual.BestHit != expected.BestHit
            || actual.WasApproximate != expected.WasApproximate
            || !actual.Hits.SequenceEqual(expected.Hits)
        )
            throw new InvalidOperationException("Triage changed a child row.");
    }
}
