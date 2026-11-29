using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Cuda;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

[Explicit]
[Category("Cuda")]
public class CudaRoutingTests
{
    [Test]
    public async Task SmallExactRequestIsCompletedOnCpuWithoutInitializingCuda()
    {
        var kernel = new ObservationKernel();
        var selected = new PublicState(Presets.Get("PS18"u8), 127UL);
        ObservationEligibility eligibility;
        using (var arena = new WorkerArena())
        {
            eligibility = ObservationKernel.AnalyzeEligibility(selected, arena);
        }
        Check(
            eligibility.IsExact && eligibility.Parent.Total == 3_835_722_190,
            "The fixed policy fixture no longer uses the exact uint branch."
        );
        Directory.CreateDirectory("TestResults");
        string diagnosticPath = Path.Combine("TestResults", "cuda-policy-routing.json");

        CudaOwner? owner = null;
        var broker = new ObservationBroker(
            kernel,
            NullLogger<ObservationBroker>.Instance,
            TimeProvider.System,
            new()
            {
                Workers = 1,
                CacheBytes = 0,
                Device = RunDevice.Cuda,
                CudaFactory = (resources, scheduler, logger, clock) =>
                    owner = new(resources, scheduler, logger, clock),
            }
        );
        CudaOwnerSnapshot before = default;
        try
        {
            using var lease = await broker
                .RequestAsync(selected)
                .WaitAsync(TimeSpan.FromSeconds(60));
            using var cpu = new WorkerArena();
            ObservationBundle expected = kernel.Evaluate(selected, cpu);
            SameBundle(lease.Bundle, expected);
            var snapshot = owner!.Snapshot;
            before = snapshot;
            Check(
                snapshot.Executions == 0
                    && snapshot.CpuSelections == 1
                    && snapshot.CatalogBuilds == 0,
                "Small exact request was sent to CUDA or rebuilt by the broker."
            );
        }
        finally
        {
            await broker.DisposeAsync();
        }
        Check(
            broker.Resources.Snapshot.ReservedBytes == 0 && owner!.Snapshot.DeviceBytes == 0,
            "Actual routing test leaked host/device reservations."
        );
        File.WriteAllText(
            diagnosticPath,
            JsonSerializer.Serialize(
                new
                {
                    Preset = "PS18",
                    Opened = 127UL,
                    UnknownCells = 38,
                    Total = eligibility.Parent.Total.ToString(),
                    Profile = "mixed-fma-v1",
                    Branch = "exact-uint",
                    eligibility.MemoNodes,
                    eligibility.PositiveNodes,
                    eligibility.UsesWideLogicalCount,
                    eligibility.IsExact,
                    ActualGpuAcceptance = before.Executions == 1,
                    CpuComparison = "all parent N/M/H/W/G; every hit and possible G-miss full 45-cell vector, Total/W/BestHit/WasApproximate; logical memo/positive-node/wide metadata",
                    DeviceBeforeDispose = before,
                    DeviceAfterDispose = owner!.Snapshot,
                    HostReservedBytesAfterDispose = broker.Resources.Snapshot.ReservedBytes,
                },
                new JsonSerializerOptions { WriteIndented = true }
            )
        );
    }

    private static void SameBundle(ObservationBundle actual, ObservationBundle expected)
    {
        Check(
            !actual.WasApproximate && !expected.WasApproximate,
            "An approximate request entered the exact CUDA route."
        );
        Check(
            actual.Parent.Total == expected.Parent.Total
                && actual.Parent.W == expected.Parent.W
                && actual.Parent.G == expected.Parent.G
                && actual.Parent.Candidates.SequenceEqual(expected.Parent.Candidates)
                && actual.Parent.Hits.SequenceEqual(expected.Parent.Hits),
            "CUDA parent differs from CPU."
        );
        Check(
            actual.LogicalParentCountMemoNodes == expected.LogicalParentCountMemoNodes
                && actual.PositiveNodeCount == expected.PositiveNodeCount
                && actual.UsesWideLogicalCount == expected.UsesWideLogicalCount,
            "CUDA eligibility metadata differs from CPU."
        );
        Check(
            actual.HitChildren.Length == expected.HitChildren.Length
                && actual.MissChildren.Length == expected.MissChildren.Length,
            "CUDA observation children are incomplete."
        );
        for (int i = 0; i < actual.HitChildren.Length; i++)
        {
            Check(
                actual.HitChildren[i].Placement == expected.HitChildren[i].Placement,
                "CUDA hit identity changed."
            );
            SameChild(actual.HitChildren[i].Summary, expected.HitChildren[i].Summary);
        }
        for (int i = 0; i < actual.MissChildren.Length; i++)
        {
            Check(
                actual.MissChildren[i].Cell == expected.MissChildren[i].Cell,
                "CUDA miss identity changed."
            );
            SameChild(actual.MissChildren[i].Summary, expected.MissChildren[i].Summary);
        }
    }

    private static void SameChild(ChildSummary actual, ChildSummary expected) =>
        Check(
            actual.Total == expected.Total
                && actual.W == expected.W
                && actual.BestHit == expected.BestHit
                && actual.WasApproximate == expected.WasApproximate
                && actual.Hits.SequenceEqual(expected.Hits),
            "CUDA child vector differs from CPU."
        );

    [Test]
    public async Task MixedRequestMayUseTheBackendWithoutChangingItsNumericProfile()
    {
        var state = new PublicState(Presets.Get("PS18"u8), 63UL);
        var kernel = new ObservationKernel();
        using var arena = new WorkerArena();
        var eligibility = ObservationKernel.AnalyzeEligibility(state, arena);
        Check(
            !eligibility.IsExact,
            $"Mixed routing fixture changed: total={eligibility.Parent.Total}, memo={eligibility.MemoNodes}, positive={eligibility.PositiveNodes}."
        );
        var backend = new TrackingBackend();
        await using var broker = Broker(kernel, RunDevice.Cuda, backend);
        using var lease = await broker.RequestAsync(state);
        Check(
            lease.Bundle.WasApproximate && backend.Calls == 1,
            "Mixed request did not reach the backend or changed profile."
        );
        Check(
            lease.Bundle.Parent.Total == eligibility.Parent.Total,
            "Mixed request changed its exact parent."
        );
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [Test]
    public async Task ExactEligibilityKeepsUintWideAndLogicalWorkspaceBoundaries()
    {
        UInt128 beyondUint = (UInt128)uint.MaxValue + 1;
        await Assert.That(ObservationKernel.IsExactBranch(3, uint.MaxValue, false, 1, 1)).IsTrue();
        await Assert.That(ObservationKernel.IsExactBranch(3, beyondUint, false, 1, 1)).IsFalse();
        await Assert.That(ObservationKernel.IsExactBranch(1, beyondUint, false, 1, 1)).IsTrue();
        await Assert.That(ObservationKernel.IsExactBranch(3, beyondUint, true, 1, 1)).IsTrue();
        int boundary = (int)(ObservationKernel.LogicalWorkspaceBytes / (2 * 48 * 4));
        await Assert
            .That(ObservationKernel.IsExactBranch(3, beyondUint, false, boundary, boundary))
            .IsFalse();
        await Assert
            .That(ObservationKernel.IsExactBranch(3, beyondUint, false, boundary + 1, boundary))
            .IsTrue();
        await Assert
            .That(ObservationKernel.IsExactBranch(3, beyondUint, false, boundary, boundary + 1))
            .IsTrue();
    }

    [Test]
    public async Task PreflightOwnsItsParentAndAgreesWithCompletedBundle()
    {
        var preset = new Preset("eligibility"u8, new(1, 9, 3), new(1, 3, 0), new(2, 2, 0));
        var state = new PublicState(preset);
        using var arena = new WorkerArena();
        var kernel = new ObservationKernel();
        var preflight = ObservationKernel.AnalyzeEligibility(state, arena);
        UInt128[] hits = preflight.Parent.Hits.ToArray();
        var bundle = kernel.Evaluate(state, arena);
        await Assert.That(preflight.Parent.Hits.SequenceEqual(hits)).IsTrue();
        await Assert.That(preflight.Parent.Total).IsEqualTo(bundle.Parent.Total);
        await Assert.That(preflight.MemoNodes).IsEqualTo(bundle.LogicalParentCountMemoNodes);
        await Assert.That(preflight.PositiveNodes).IsEqualTo(bundle.PositiveNodeCount);
        await Assert.That(preflight.UsesWideLogicalCount).IsEqualTo(bundle.UsesWideLogicalCount);
        await Assert.That(preflight.IsExact).IsEqualTo(!bundle.WasApproximate);
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task CpuDefaultParentOnlyAndUnsupportedStatesNeverSubmitCudaWork()
    {
        var preset = new Preset("cpu-routing"u8, new(1, 9, 2), new(1, 3, 0), new(2, 2, 0));
        var state = new PublicState(preset);
        var backend = new TrackingBackend();
        await using (var broker = Broker(new ObservationKernel(), RunDevice.Cpu, backend))
        {
            using var lease = await broker.RequestAsync(state);
            await Assert.That(backend.Calls).IsEqualTo(0);
        }
        await using (var broker = Broker(new ObservationKernel(), RunDevice.Cuda, backend))
        {
            using var parent = await broker.RequestParentAsync(state);
            using var lease = await broker.RequestAsync(state);
            await Assert.That(backend.Calls).IsEqualTo(0);
        }
        var fake = new DelegatingKernel();
        await using (var broker = Broker(fake, RunDevice.Cuda, new TrackingBackend()))
        {
            using var lease = await broker.RequestAsync(state);
            await Assert.That(fake.Calls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task PolicyRouteRequiresThePublishedRootFamilyAndAtLeast38UnknownCells()
    {
        var preset = Presets.Get("PS18"u8);
        await Assert.That(CudaOwner.Supports(new PublicState(preset))).IsTrue();
        await Assert.That(CudaOwner.Supports(new PublicState(preset, 127UL))).IsTrue();
        await Assert.That(CudaOwner.Supports(new PublicState(preset, 255UL))).IsFalse();
        var small = new Preset("small-root"u8, new(1, 2, 1), new(1, 3, 1), new(1, 4, 0));
        await Assert.That(CudaOwner.Supports(new PublicState(small))).IsFalse();
        var wrongGeometry = new Preset("wrong-root"u8, new(1, 2, 7), new(1, 3, 3), new(1, 3, 2));
        await Assert.That(CudaOwner.Supports(new PublicState(wrongGeometry))).IsFalse();
    }

    [Test]
    public async Task DeviceTeardownFailureStillReleasesCpuWorkersAndReservations()
    {
        var backend = new TrackingBackend { ThrowOnDispose = true };
        var broker = Broker(new ObservationKernel(), RunDevice.Cuda, backend);
        var preset = new Preset("teardown"u8, new(1, 9, 2), new(1, 3, 0), new(2, 2, 0));
        using (var lease = await broker.RequestAsync(new PublicState(preset))) { }
        await Assert.That(async () => await broker.DisposeAsync()).Throws<CudaExecutionException>();
        await Assert.That(broker.Scheduler.Snapshot.ActiveWorkers).IsEqualTo(0);
        await Assert.That(broker.Resources.Snapshot.ReservedBytes).IsEqualTo(0L);
        await Assert
            .That(RunEvents.StatusFor(RunStopReason.DeviceFailure))
            .IsEqualTo(RunStatus.Failed);
    }

    private static ObservationBroker Broker(
        IObservationKernel kernel,
        RunDevice device,
        TrackingBackend backend
    ) =>
        new(
            kernel,
            NullLogger<ObservationBroker>.Instance,
            TimeProvider.System,
            new()
            {
                Workers = 1,
                Device = device,
                CudaFactory = (_, _, _, _) => backend,
            }
        );

    private sealed class TrackingBackend : IObservationBackend
    {
        public int Calls;
        public bool ThrowOnDispose;

        public Task<ObservationBundle?> TryEvaluateAsync(
            PublicState state,
            CancellationToken cancellationToken = default
        )
        {
            Calls++;
            return Task.FromResult<ObservationBundle?>(null);
        }

        public ValueTask DisposeAsync()
        {
            if (ThrowOnDispose)
                throw new CudaExecutionException("Injected teardown failure.");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelegatingKernel : IObservationKernel
    {
        public ReadOnlySpan<byte> NumericProfile => ObservationBundle.NumericProfile;
        public int Calls;

        public ObservationBundle Evaluate(
            PublicState state,
            WorkerArena arena,
            CancellationToken cancellationToken = default
        )
        {
            Calls++;
            return new ObservationKernel().Evaluate(state, arena, cancellationToken);
        }
    }
}
