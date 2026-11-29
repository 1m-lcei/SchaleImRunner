using System.Numerics;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class CoverTests
{
    [Test]
    public void EveryFourCellConstraintFamilyMatchesIndependentSubsetOracle()
    {
        for (int family = 1; family < (1 << 15); family++)
        {
            ulong[] masks = Enumerable
                .Range(1, 15)
                .Where(mask => (family & (1 << (mask - 1))) != 0)
                .Select(mask => (ulong)mask)
                .ToArray();
            Check(masks, 15);
        }
    }

    [Test]
    public void SeededGeometryFixturesMatchIndependentSubsetOracle()
    {
        var random = new Random(20987);
        for (int example = 0; example < 100; example++)
        {
            ulong[] masks = Enumerable
                .Range(0, 1 + random.Next(8))
                .Select(_ => (ulong)random.Next(1, 256))
                .ToArray();
            Check(masks, 255);
        }
    }

    [Test]
    public async Task DuplicateCandidatesStillCountAndCancellationIsObserved()
    {
        // The unique minimum cover is {0,1}; repeated typed candidates favor cell 1.
        ulong[] placements = [1, 2, 2, 3];
        await Assert
            .That(ReferencePolicyEvaluator.SelectCover(3, placements, default))
            .IsEqualTo(1);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert
            .That(() => ReferencePolicyEvaluator.MinimumCover(3, placements, cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    private static void Check(ulong[] masks, ulong eligible)
    {
        // Enumerate subsets in ascending cell-list order, independently of the solver's bit tie-break.
        ulong expected = Enumerable
            .Range(0, (int)eligible + 1)
            .Select(set => (ulong)set)
            .Where(set => masks.All(mask => (mask & set) != 0))
            .OrderBy(set => BitOperations.PopCount(set))
            .ThenBy(set =>
                string.Join(",", Enumerable.Range(0, 8).Where(cell => (set & (1UL << cell)) != 0))
            )
            .First();
        ulong actual = ReferencePolicyEvaluator.MinimumCover(eligible, masks, default);
        if (actual != expected)
            throw new InvalidOperationException(
                $"Cover mismatch: expected {expected}, actual {actual}."
            );
        int choice = Enumerable
            .Range(0, 8)
            .Where(cell => (expected & (1UL << cell)) != 0)
            .OrderByDescending(cell => masks.Count(mask => (mask & (1UL << cell)) != 0))
            .ThenBy(cell => cell)
            .First();
        if (ReferencePolicyEvaluator.SelectCover(eligible, masks, default) != choice)
            throw new InvalidOperationException("Unweighted candidate-count tie-break changed.");
    }
}
