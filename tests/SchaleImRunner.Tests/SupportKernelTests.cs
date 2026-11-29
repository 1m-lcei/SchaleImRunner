using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class SupportKernelTests
{
    [Test]
    public async Task EveryTinyRegionMatchesIndependentTypedWorldEnumeration()
    {
        ItemKind[][] fixtures =
        [
            [new(1, 2, 2), new(1, 1, 0), new(1, 1, 0)],
            [new(1, 2, 1), new(1, 2, 1), new(1, 1, 0)],
            [new(1, 2, 2), new(1, 1, 1), new(1, 1, 0)],
            [new(1, 1, 1), new(1, 1, 1), new(1, 1, 1)],
        ];
        using var arena = new WorkerArena();
        foreach (var kinds in fixtures)
        {
            var preset = new Preset("support-oracle"u8, kinds);
            var geometry = new GeometryCatalog(preset);
            for (int subset = 0; subset < 256; subset++)
            {
                ulong region = 0;
                for (int bit = 0; bit < 8; bit++)
                    if ((subset & (1 << bit)) != 0)
                        region |= 1UL << (bit / 4 * Cells.Columns + bit % 4);
                var state = new PublicState(preset, Cells.All & ~region);
                var placements = geometry.Placements.ToArray();
                var supported = new bool[placements.Length];
                var chosen = new int[state.RemainingCount];
                var remaining = state.Remaining.ToArray();
                bool possible = Enumerate(0, 0, 0);
                if (!possible)
                {
                    await Assert
                        .That(() => Analyze(state, arena, true))
                        .Throws<InconsistentPublicStateException>();
                    continue;
                }
                ulong expected = 0;
                var masks = new List<ulong>();
                for (int id = 0; id < supported.Length; id++)
                    if (supported[id])
                    {
                        expected |= placements[id].Mask;
                        masks.Add(placements[id].Mask);
                    }
                var (G, Masks) = Analyze(state, arena, true);
                await Assert.That(G).IsEqualTo(expected);
                await Assert.That(Masks.SequenceEqual(masks)).IsTrue();
                await Assert.That(Analyze(state, arena, false).G).IsEqualTo(expected);
                await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
                await Assert.That(arena.PeakReservedBytes >= arena.RetainedBytes).IsTrue();

                bool Enumerate(int start, int depth, ulong occupied)
                {
                    if (depth == chosen.Length)
                    {
                        foreach (int id in chosen)
                            supported[id] = true;
                        return true;
                    }
                    bool found = false;
                    for (int id = start; id < placements.Length; id++)
                    {
                        var p = placements[id];
                        if (
                            remaining[p.Kind] == 0
                            || (p.Mask & ~region) != 0
                            || (p.Mask & occupied) != 0
                        )
                            continue;
                        remaining[p.Kind]--;
                        chosen[depth] = id;
                        found |= Enumerate(id + 1, depth + 1, occupied | p.Mask);
                        remaining[p.Kind]++;
                    }
                    return found;
                }
            }
        }
    }

    [Test]
    public async Task EveryPresetAndObservedPrefixMatchesExactWithoutMemoCrossContamination()
    {
        using var arena = new WorkerArena();
        foreach (var preset in Presets.All)
        {
            var sampler = new CompiledSampler(preset);
            var board = sampler.Unrank(sampler.Total / 2);
            var state = new PublicState(preset);
            for (int cell = 0; cell < Cells.Count && state.RemainingCount >= 2; cell++)
            {
                var expected = ExactKernel.Analyze(state, arena);
                var (G, Masks) = Analyze(state, arena, true);
                await Assert.That(G).IsEqualTo(expected.G);
                await Assert.That(G).IsEqualTo(expected.W);
                var masks = expected
                    .Candidates.ToArray()
                    .Select(p => p.Placement.Mask)
                    .Order()
                    .ToArray();
                await Assert.That(Masks.Order().SequenceEqual(masks)).IsTrue();
                await Assert.That(Analyze(state, arena, false).G).IsEqualTo(expected.G);
                // Reuse the same arena in the opposite direction too.
                await Assert
                    .That(ExactKernel.Analyze(state, arena).Total)
                    .IsEqualTo(expected.Total);
                Placement? hit = null;
                foreach (var p in board)
                    if ((p.Mask & (1UL << cell)) != 0)
                    {
                        hit = p;
                        break;
                    }
                state = state.Observe(cell, hit).RecoverAll();
                while (cell + 1 < Cells.Count && (state.Opened & (1UL << (cell + 1))) != 0)
                    cell++;
            }
        }
    }

    [Test]
    public async Task CancellationLimitsAndImpossibleStateReleaseArena()
    {
        var preset = new Preset("support-limits"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        using var arena = new WorkerArena();
        await Assert
            .That(() =>
                SupportKernel.Select<P01Strategy, ulong>(new(preset), arena, static (g, _) => g)
            )
            .Throws<InvalidOperationException>();
        await Assert
            .That(() =>
                SupportKernel.Select<G07Strategy, ulong>(
                    new(preset),
                    arena,
                    static (g, _) => g,
                    new CancellationToken(true)
                )
            )
            .Throws<OperationCanceledException>();
        await Assert
            .That(() => Analyze(new(preset, Cells.All & ~3UL), arena, true))
            .Throws<InconsistentPublicStateException>();
        await Assert.That(arena.ActiveReservedBytes).IsEqualTo(0L);
        using var tiny = new WorkerArena(1);
        await Assert
            .That(() => Analyze(new(preset), tiny, false))
            .Throws<ObservationResourceLimitException>();
        await Assert.That(tiny.ActiveReservedBytes).IsEqualTo(0L);
        await Assert.That(Analyze(new(preset), arena, true).G).IsEqualTo(Cells.All);
    }

    private static (ulong G, ulong[] Masks) Analyze(
        PublicState state,
        WorkerArena arena,
        bool candidates
    ) =>
        candidates
            ? SupportKernel.Select<C06Strategy, (ulong, ulong[])>(
                state,
                arena,
                static (g, masks) => (g, masks.ToArray())
            )
            : SupportKernel.Select<G07Strategy, (ulong, ulong[])>(
                state,
                arena,
                static (g, masks) => (g, masks.ToArray())
            );
}
