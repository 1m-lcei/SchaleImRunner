using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class ContinuationCounterTests
{
    [Test]
    public void TypedWorldsAndRepeatedStatesMatchExhaustiveInferenceEvenWithOneSlot()
    {
        ItemKind[][] fixtures =
        [
            [new(1, 1, 1), new(1, 1, 1), new(1, 2, 1)],
            [new(1, 2, 2), new(1, 2, 1), new(1, 1, 0)],
            [new(1, 2, 1), new(1, 1, 0), new(1, 1, 0)],
            [new(1, 1, 0), new(1, 1, 0), new(1, 1, 0)],
        ];
        foreach (var kinds in fixtures)
        {
            var preset = new Preset("counter-worlds"u8, kinds);
            var reference = new ReferenceInference(preset);
            foreach (long bytes in new[] { (long)ContinuationCounter.EntryBytes(preset), 65536L })
            {
                var counter = new ContinuationCounter(preset, bytes, token: default);
                var wide = new ContinuationCounter<UInt128>(
                    preset,
                    Math.Max(bytes, 32),
                    token: default
                );
                for (int repeat = 0; repeat < 2; repeat++)
                for (int subset = 0; subset < 64; subset++)
                {
                    ulong region = 0;
                    for (int bit = 0; bit < 6; bit++)
                        if ((subset & (1 << bit)) != 0)
                            region |= 1UL << (bit / 3 * Cells.Columns + bit % 3);
                    var state = new PublicState(preset, Cells.All & ~region);
                    ExactAnalysis expected;
                    try
                    {
                        expected = reference.Analyze(state);
                    }
                    catch (InvalidOperationException)
                    {
                        Throws<InvalidOperationException>(() => counter.Analyze(state));
                        continue;
                    }
                    Equal(counter.Analyze(state), expected, state.RemainingCount);
                    Equal(wide.Analyze(state), expected, state.RemainingCount);
                }
                if (counter.EstimatedBytes > bytes + 16L * 1024 * 1024)
                    throw new InvalidOperationException("Counter exceeded its fixed cache budget.");
                if (
                    counter.CacheCapacity == 1
                    && preset.Area != 0
                    && counter.CacheReplacements == 0
                )
                    throw new InvalidOperationException(
                        "Collision fixture did not replace cache entries."
                    );
            }
        }
    }

    [Test]
    public void RecoveryStatesCancellationAndPresetBoundaryAreChecked()
    {
        if (
            ContinuationCounter.EntryBytes(
                new Preset("counter-layout"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0))
            ) != 16
        )
            throw new InvalidOperationException(
                "Unexpected continuation count cache entry layout."
            );
        var preset = new Preset("counter-recovery"u8, new(1, 2, 2), new(1, 1, 1), new(1, 1, 0));
        var recovered = new Placement(0, Cells.Rectangle(0, 0, 1, 2));
        ulong unknown = Cells.Rectangle(1, 0, 2, 3);
        var state = new PublicState(preset, Cells.All & ~unknown, [recovered]);
        var counter = new ContinuationCounter(preset, 32, token: default);
        Equal(counter.Analyze(state), new ReferenceInference(preset).Analyze(state), 2);
        int fallbackCalls = 0;
        var limited = new ContinuationCounter(
            preset,
            32,
            1,
            s =>
            {
                fallbackCalls++;
                return new ReferenceInference(preset).Analyze(s);
            },
            token: default
        );
        Equal(limited.Analyze(state), new ReferenceInference(preset).Analyze(state), 2);
        if (limited.WorkspaceFallbacks != 1 || fallbackCalls != 1)
            throw new InvalidOperationException(
                "Prefix workspace overflow did not use its exact fallback."
            );
        using var fallbackCancellation = new CancellationTokenSource();
        var canceledLimited = new ContinuationCounter(
            preset,
            32,
            1,
            s =>
            {
                throw new InvalidOperationException(
                    "Cancellation must not invoke workspace fallback."
                );
            },
            token: fallbackCancellation.Token
        );
        fallbackCancellation.Cancel();
        Throws<OperationCanceledException>(() => canceledLimited.Analyze(state));
        var other = new Preset("other-counter"u8, preset.Kinds);
        Throws<ArgumentException>(() => counter.Analyze(new(other)));
        Throws<ArgumentOutOfRangeException>(() =>
            new ContinuationCounter(preset, 15, token: default)
        );
        using var cancellation = new CancellationTokenSource();
        var canceled = new ContinuationCounter(preset, 32, token: cancellation.Token);
        cancellation.Cancel();
        Throws<OperationCanceledException>(() => canceled.Analyze(state));
    }

    [Test]
    public void ReturnedAnalysisOwnsItsCandidatesAndHitsAcrossSubsequentQueries()
    {
        var preset = new Preset("counter-owned-output"u8, new(1, 2, 1), new(1, 1, 1), new(1, 1, 0));
        var initial = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 3));
        var counter = new ContinuationCounter(preset, 65536, token: default);
        var analysis = counter.Analyze(initial);
        var candidates = analysis.Candidates.ToArray();
        var hits = analysis.Hits.ToArray();
        counter.Analyze(initial.Observe(0, null));
        counter.Analyze(initial.Observe(0, new Placement(0, 3)).RecoverAll());
        if (!analysis.Candidates.SequenceEqual(candidates) || !analysis.Hits.SequenceEqual(hits))
            throw new InvalidOperationException(
                "A later query changed a retained parent analysis."
            );
        Equal(analysis, new ReferenceInference(preset).Analyze(initial), 2);
    }

    [Test]
    public void PresetBoundSelectsNarrowCountsAndKeepsWideTypedWorlds()
    {
        foreach (var preset in Presets.All)
        {
            var counter = new ContinuationCounter(preset, 65536, token: default);
            if (!counter.UsesUInt64 || counter.CacheBytes != (long)counter.CacheCapacity * 16)
                throw new InvalidOperationException(
                    "Published presets should use compact count caches."
                );
        }
        var widePreset = new Preset("counter-wide"u8, new(1, 1, 15), new(1, 1, 15), new(1, 1, 15));
        var wide = new ContinuationCounter(widePreset, 65536, token: default);
        var discovered = new Placement[42];
        for (int kind = 0; kind < 3; kind++)
        for (int item = 0; item < 14; item++)
            discovered[kind * 14 + item] = new(kind, 1UL << (kind * 14 + item));
        var state = new PublicState(widePreset, (1UL << 42) - 1, discovered);
        Equal(wide.Analyze(state), new ReferenceInference(widePreset).Analyze(state), 3);
        if (wide.UsesUInt64 || wide.CacheBytes != (long)wide.CacheCapacity * 32)
            throw new InvalidOperationException(
                "Wide typed-world counts must retain UInt128 storage."
            );
    }

    private static void Equal(ExactAnalysis actual, ExactAnalysis expected, int remaining)
    {
        if (
            actual.Total != expected.Total
            || actual.W != expected.W
            || actual.G != expected.G
            || !actual.Hits.SequenceEqual(expected.Hits)
            || !actual.Candidates.SequenceEqual(expected.Candidates)
        )
            throw new InvalidOperationException(
                "Continuation count differs from exhaustive typed worlds."
            );
        UInt128 sum = 0;
        foreach (CandidateMass candidate in actual.Candidates)
            sum = checked(sum + candidate.Mass);
        if (sum != checked(actual.Total * (uint)remaining))
            throw new InvalidOperationException(
                "World candidate masses do not sum to remaining items."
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
