using System.Security.Cryptography;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class ObservationBundleTests
{
    [Test]
    public async Task ChildSummarySharesImmutableHitsAcrossArenaReuse()
    {
        var preset = new Preset("shared-row"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~7UL);
        using var arena = new WorkerArena();
        var parent = ExactKernel.Analyze(state, arena);
        var summary = parent.ToChildSummary();
        bool shared = summary.Hits == parent.Hits;
        _ = ExactKernel.Analyze(state.Observe(0, null), arena);
        await Assert.That(shared).IsTrue();
        await Assert.That(summary.Total).IsEqualTo((UInt128)3);
        await Assert.That(summary.Hits[0]).IsEqualTo((UInt128)1);
        await Assert.That(summary.WasApproximate).IsFalse();
    }

    [Test]
    public async Task FmaRowsHaveAFixedRegressionDigest()
    {
        // Frozen new-profile output, not an independent accuracy oracle; binomial checks below are independent.
        var preset = new Preset("singletons"u8, new(1, 1, 11), new(1, 1, 0), new(1, 1, 0));
        using var arena = new WorkerArena();
        var bundle = new ObservationKernel().Evaluate(new(preset), arena);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(checked((ulong)bundle.Parent.Total));
        writer.Write(bundle.WasApproximate);
        foreach (var hit in bundle.HitChildren)
        {
            writer.Write(hit.Placement.Kind);
            writer.Write(hit.Placement.Mask);
            WriteRow(hit.Summary);
        }
        foreach (var miss in bundle.MissChildren)
        {
            writer.Write(miss.Cell);
            WriteRow(miss.Summary);
        }
        writer.Flush();
        Span<byte> hex = stackalloc byte[64];
        Convert.TryToHexString(
            SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))),
            hex,
            out _
        );
        await Assert
            .That(
                hex.SequenceEqual(
                    "1CE7895D1FC24541D83DD18110416AAA75E0293D4D603E839E7CABAE3EE9BEC0"u8
                )
            )
            .IsTrue();

        void WriteRow(ChildSummary summary)
        {
            writer.Write(checked((ulong)summary.Total));
            foreach (var value in summary.Hits)
                writer.Write(checked((ulong)value));
        }
    }

    [Test]
    public async Task Ps17InitialUsesFmaWithStableLogicalCountsWithinTheDefaultArena()
    {
        var preset = Presets.Get("PS17"u8);
        using var arena = new WorkerArena();
        var bundle = new ObservationKernel().Evaluate(new(preset), arena);
        await Assert.That(bundle.Parent.Total).IsEqualTo((UInt128)1361335421122);
        await Assert.That(bundle.LogicalParentCountMemoNodes).IsEqualTo(194007);
        await Assert.That(bundle.PositiveNodeCount).IsEqualTo(187831);
        await Assert.That(bundle.WasApproximate).IsTrue();
        await Assert.That(bundle.HitChildren.Length).IsEqualTo(186);
        await Assert.That(bundle.MissChildren.Length).IsEqualTo(45);
        UInt128 hitSum = 0,
            massSum = 0;
        foreach (var hit in bundle.Parent.Hits)
            hitSum += hit;
        foreach (var candidate in bundle.Parent.Candidates)
            massSum += candidate.Mass;
        await Assert.That(hitSum).IsEqualTo(bundle.Parent.Total * (uint)preset.Area);
        await Assert.That(massSum).IsEqualTo(bundle.Parent.Total * 12);
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task AllTypedChildRowsMatchIndependentTinyWorlds()
    {
        var preset = new Preset("tiny-bundle"u8, new(1, 2, 1), new(1, 1, 1), new(1, 1, 0));
        ulong region = Cells.Rectangle(0, 0, 2, 3);
        var state = new PublicState(preset, Cells.All & ~region);
        var worlds = new List<Placement[]>();
        for (int row = 0; row < 2; row++)
        for (int col = 0; col < 3; col++)
            foreach (var (Dr, Dc) in new[] { (Dr: 0, Dc: 1), (Dr: 1, Dc: 0) })
            {
                int r = row + Dr,
                    c = col + Dc;
                if (r >= 2 || c >= 3)
                    continue;
                ulong domino = (1UL << (row * 9 + col)) | (1UL << (r * 9 + c));
                for (int sr = 0; sr < 2; sr++)
                for (int sc = 0; sc < 3; sc++)
                {
                    ulong singleton = 1UL << (sr * 9 + sc);
                    if ((domino & singleton) == 0)
                        worlds.Add([new(0, domino), new(1, singleton)]);
                }
            }
        using var arena = new WorkerArena();
        var kernel = new ObservationKernel();
        var result = kernel.Evaluate(state, arena);
        await Assert.That(result.Parent.Total).IsEqualTo((UInt128)worlds.Count);
        await Assert.That(result.WasApproximate).IsFalse();
        foreach (var hit in result.HitChildren.ToArray())
        {
            var remaining = worlds
                .Where(w => w.Contains(hit.Placement))
                .Select(w => w.Where(p => p != hit.Placement).ToArray())
                .ToArray();
            await Check(hit.Summary, remaining);
        }
        foreach (var miss in result.MissChildren.ToArray())
            await Check(
                miss.Summary,
                worlds.Where(w => w.All(p => (p.Mask & (1UL << miss.Cell)) == 0)).ToArray()
            );
        var frozen = result.HitChildren[0].Summary.Hits.ToArray();
        kernel.Evaluate(state.Observe(0, null), arena);
        await Assert
            .That(result.HitChildren[0].Summary.Hits.ToArray().SequenceEqual(frozen))
            .IsTrue();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    private static async Task Check(ChildSummary summary, Placement[][] worlds)
    {
        await Assert.That(summary.Total).IsEqualTo((UInt128)worlds.Length);
        for (int cell = 0; cell < 45; cell++)
            await Assert
                .That(summary.Hits[cell])
                .IsEqualTo((UInt128)worlds.Count(w => w.Any(p => (p.Mask & (1UL << cell)) != 0)));
    }

    [Test]
    public async Task UintBoundaryUsesExactThenActualFloatRows()
    {
        foreach (int count in new[] { 10, 11 })
        {
            var preset = new Preset("singletons"u8, new(1, 1, count), new(1, 1, 0), new(1, 1, 0));
            using var arena = new WorkerArena();
            var result = new ObservationKernel().Evaluate(new(preset), arena);
            await Assert.That(result.Parent.Total).IsEqualTo(Choose(45, count));
            await Assert.That(result.WasApproximate).IsEqualTo(count == 11);
            foreach (var hit in result.HitChildren.ToArray())
                for (int cell = 0; cell < 45; cell++)
                {
                    UInt128 expected =
                        (hit.Placement.Mask & (1UL << cell)) != 0 ? 0 : Choose(43, count - 2);
                    double error = Math.Abs((double)hit.Summary.Hits[cell] - (double)expected);
                    await Assert.That(error <= (count == 10 ? 0 : 4096)).IsTrue();
                }
            foreach (var miss in result.MissChildren.ToArray())
                for (int cell = 0; cell < 45; cell++)
                {
                    UInt128 expected = cell == miss.Cell ? 0 : Choose(43, count - 1);
                    double error = Math.Abs((double)miss.Summary.Hits[cell] - (double)expected);
                    await Assert.That(error <= (count == 10 ? 0 : 16384)).IsTrue();
                }
            await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
        }
    }

    [Test]
    public async Task LogicalWorkspaceBoundariesAreIndependentOfArenaCapacity()
    {
        await Assert.That(ObservationKernel.FitsLogicalWorkspace(349525, 1, 4)).IsTrue();
        await Assert.That(ObservationKernel.FitsLogicalWorkspace(349526, 1, 4)).IsFalse();
        await Assert.That(ObservationKernel.FitsLogicalWorkspace(1, 349525, 4)).IsTrue();
        await Assert.That(ObservationKernel.FitsLogicalWorkspace(1, 349526, 4)).IsFalse();
        await Assert.That(ObservationKernel.FitsLogicalWorkspace(174762, 1, 8)).IsTrue();
        await Assert.That(ObservationKernel.FitsLogicalWorkspace(174763, 1, 8)).IsFalse();
    }

    [Test]
    public async Task CancelAndFaultReleaseActiveReservationsAndAllowReuse()
    {
        var preset = new Preset("cancel"u8, new(1, 2, 1), new(1, 1, 1), new(1, 1, 0));
        var kernel = new ObservationKernel();
        using var arena = new WorkerArena(maxStates: 1);
        await Assert
            .That(() => kernel.Evaluate(new(preset), arena, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
        await Assert
            .That(() => kernel.Evaluate(new(preset), arena))
            .Throws<ObservationResourceLimitException>();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
        var empty = new Preset("empty"u8, new(1, 1, 0), new(1, 1, 0), new(1, 1, 0));
        await Assert.That(kernel.Evaluate(new(empty), arena).Parent.Total).IsEqualTo((UInt128)1);
    }

    [Test]
    public async Task ExactFallbackHandlesHitAndMissChildren()
    {
        var preset = new Preset("one-item"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));
        ulong region = Cells.Rectangle(0, 0, 2, 3);
        var state = new PublicState(preset, Cells.All & ~region);
        using var arena = new WorkerArena();
        var bundle = new ObservationKernel().Evaluate(state, arena);
        await Assert.That(bundle.Parent.Total).IsEqualTo((UInt128)6);
        await Assert.That(bundle.HitChildren.Length).IsEqualTo(6);
        await Assert.That(bundle.MissChildren.Length).IsEqualTo(6);
        foreach (var hit in bundle.HitChildren.ToArray())
        {
            await Assert.That(hit.Summary.Total).IsEqualTo((UInt128)1);
            await Assert.That(hit.Summary.W).IsEqualTo(0UL);
        }
        foreach (var miss in bundle.MissChildren.ToArray())
        {
            await Assert.That(miss.Summary.Total).IsEqualTo((UInt128)5);
            for (int cell = 0; cell < Cells.Count; cell++)
                await Assert
                    .That(miss.Summary.Hits[cell])
                    .IsEqualTo((region & (1UL << cell)) != 0 && cell != miss.Cell ? (UInt128)1 : 0);
        }
    }

    [Test]
    public async Task WideParentKeepsExactFullChildRows()
    {
        var preset = new Preset("wide-bundle"u8, new(1, 1, 15), new(1, 1, 15), new(1, 1, 15));
        using var arena = new WorkerArena();
        var result = new ObservationKernel().Evaluate(new(preset), arena);
        UInt128 expected = checked(Choose(45, 15) * Choose(30, 15));
        await Assert.That(result.Parent.Total).IsEqualTo(expected);
        await Assert.That(result.WasApproximate).IsFalse();
        await Assert.That(result.MissChildren.Length).IsEqualTo(0);
        foreach (var hit in result.HitChildren.ToArray())
        {
            await Assert.That(hit.Summary.Total).IsEqualTo(expected / 3);
            for (int cell = 0; cell < 45; cell++)
                await Assert
                    .That(hit.Summary.Hits[cell])
                    .IsEqualTo((hit.Placement.Mask & (1UL << cell)) != 0 ? 0 : expected / 3);
        }
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task ParentMemoSnapshotPrecedesMarginalZeroNodes()
    {
        var preset = new Preset("filled-dominoes"u8, new(1, 2, 3), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 3));
        using var arena = new WorkerArena();
        var result = new ObservationKernel().Evaluate(state, arena);
        // Five nonterminal suffix states; skip probes during marginal construction add four dead states.
        await Assert.That(result.Parent.Total).IsEqualTo((UInt128)3);
        await Assert.That(result.LogicalParentCountMemoNodes).IsEqualTo(5);
        await Assert.That(result.PositiveNodeCount).IsEqualTo(5);
    }

    private static UInt128 Choose(int n, int k)
    {
        UInt128 result = 1;
        for (int i = 1; i <= k; i++)
            result = checked(result * (uint)(n - i + 1)) / (uint)i;
        return result;
    }
}
