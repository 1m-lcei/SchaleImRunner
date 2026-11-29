using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class SingleItemPolicyTests
{
    [Test]
    public void SymmetryShortCircuitPreservesReplayChoicesBeforeGreedyCostTieBreaking()
    {
        var ps09 = new PublicState(
            Presets.Get("PS09"u8),
            31816300684873UL,
            [
                new(0, 60246982656UL),
                new(1, 57344UL),
                new(1, 262657UL),
                new(1, 7516192768UL),
                new(1, 962072674304UL),
                new(1, 30786325577728UL),
                new(2, 525312UL),
            ]
        );
        var ps13 = new PublicState(
            Presets.Get("PS13"u8),
            29958906789383UL,
            [
                new(0, 1838599UL),
                new(1, 6303744UL),
                new(1, 12910067712UL),
                new(1, 206561083392UL),
                new(1, 26439818674176UL),
                new(2, 196608UL),
                new(2, 3298534883328UL),
            ]
        );
        if (SingleItemPolicy.Select(ps09) != 11 || SingleItemPolicy.Select(ps13) != 5)
            throw new InvalidOperationException(
                "Symmetric choices must retain the first coordinate."
            );
        CheckChain(ps09);
        CheckChain(ps13);
        if (
            SingleItemPolicy.OriginalCost(ps09) == SingleItemPolicy.Cost(ps09)
            && SingleItemPolicy.OriginalCost(ps13) == SingleItemPolicy.Cost(ps13)
        )
            throw new InvalidOperationException("Original greedy must remain distinct from P01.");
    }

    [Test]
    public void EveryShapeAndKindMatchesReferenceSelectionsAndRepeatedP01Cost()
    {
        for (int height = 1; height <= Cells.Rows; height++)
        for (int width = 1; width <= Cells.Columns; width++)
        for (int kind = 0; kind < 3; kind++)
        {
            ItemKind[] kinds = [new(1, 1, 0), new(1, 1, 0), new(1, 1, 0)];
            kinds[kind] = new(height, width, 1);
            var preset = new Preset("single-item-oracle"u8, kinds);
            foreach (ulong opened in new[] { 0UL, 1UL, 0b10101UL | (1UL << 22) | (1UL << 43) })
            {
                var state = new PublicState(preset, opened);
                if (!Cells.Placements(height, width).ToArray().Any(m => (m & opened) == 0))
                    continue;
                CheckChain(state);
            }
        }
    }

    [Test]
    public void RecoveredItemsAndDisconnectedUnknownRegionsMatchReference()
    {
        var preset = new Preset("recovered-single"u8, new(1, 2, 1), new(2, 2, 1), new(1, 1, 0));
        var recovered = new Placement(1, Cells.Rectangle(0, 0, 2, 2));
        ulong unknown = Cells.Rectangle(2, 0, 2, 4) | Cells.Rectangle(0, 6, 4, 3);
        unknown &= ~(1UL << 25);
        CheckChain(new PublicState(preset, Cells.All & ~unknown, [recovered]));
    }

    [Test]
    public void InvalidStatesAndCancellationAreRejected()
    {
        var preset = new Preset("single-invalid"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Throws<OperationCanceledException>(() =>
            SingleItemPolicy.Select(state, cancellation.Token)
        );
        Throws<OperationCanceledException>(() => SingleItemPolicy.Cost(state, cancellation.Token));
        Throws<OperationCanceledException>(() =>
            SingleItemPolicy.OriginalCost(state, cancellation.Token)
        );
        var hit = new Placement(0, Cells.Rectangle(0, 0, 1, 2));
        foreach (
            var invalid in new[]
            {
                new PublicState(preset, Cells.All),
                new PublicState(preset, 1, [hit]),
                new PublicState(preset, hit.Mask, [hit]),
                new PublicState(new Preset("two"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0))),
            }
        )
        {
            Throws<InvalidOperationException>(() => SingleItemPolicy.Select(invalid));
            Throws<InvalidOperationException>(() => SingleItemPolicy.Cost(invalid));
            Throws<InvalidOperationException>(() => SingleItemPolicy.OriginalCost(invalid));
        }
    }

    private static void CheckChain(PublicState initial)
    {
        CheckOriginalCost(initial);
        var reference = new ReferencePolicyEvaluator(initial.Preset);
        var inference = new ReferenceInference(initial.Preset);
        var state = initial;
        UInt128 cost = 0;
        while (true)
        {
            int expected = reference
                .Evaluate(
                    Policy.PrepareReference(
                        state,
                        PolicyMemory.Create(StrategyId.P01, state.Generation)
                    )
                )
                .Cell;
            int actual = SingleItemPolicy.Select(state);
            if (actual != expected)
                throw new InvalidOperationException(
                    $"Single-item cell differs: {actual} != {expected}; opened={state.Opened}."
                );
            var analysis = inference.Analyze(state);
            UInt128 misses = analysis.Total - analysis.Hits[expected];
            cost += misses;
            if (misses == 0)
                break;
            state = state.Observe(expected, null);
        }
        if (SingleItemPolicy.Cost(initial) != cost)
            throw new InvalidOperationException(
                "Single-item cost differs from repeated reference P01."
            );
    }

    private static void CheckOriginalCost(PublicState initial)
    {
        var inference = new ReferenceInference(initial.Preset);
        var state = initial;
        UInt128 expected = 0;
        while (true)
        {
            var analysis = inference.Analyze(state);
            int cell = -1;
            foreach (int candidate in Cells.Indices(analysis.G))
                if (cell < 0 || analysis.Hits[candidate] > analysis.Hits[cell])
                    cell = candidate;
            UInt128 misses = analysis.Total - analysis.Hits[cell];
            expected += misses;
            if (misses == 0)
                break;
            state = state.Observe(cell, null);
        }
        if (SingleItemPolicy.OriginalCost(initial) != expected)
            throw new InvalidOperationException(
                "Original greedy cost differs from exhaustive inference."
            );
    }

    private static void Throws<T>(Action action)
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
