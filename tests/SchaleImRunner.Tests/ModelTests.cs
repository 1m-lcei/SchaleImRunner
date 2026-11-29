using SchaleImRunner.Execution;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class ModelTests
{
    [Test]
    public void ObservationsShareThePresetAndItsOwnedDefinition()
    {
        byte[] id = "shared-definition"u8.ToArray();
        ItemKind[] kinds = [new(1, 2, 2), new(1, 1, 1), new(1, 1, 0)];
        var preset = new Preset(id, kinds);
        id[0] = 0;
        kinds[0] = new(5, 9, 1);
        var initial = new PublicState(preset);
        var first = initial.Observe(0, new Placement(0, 3));
        var recovered = first.RecoverAll();
        var miss = recovered.Observe(44, null);
        var second = miss.Observe(2, new Placement(0, 12)).RecoverAll();
        var complete = second.Observe(4, new Placement(1, 16));
        foreach (var state in new[] { initial, first, recovered, miss, second, complete })
        {
            if (
                !ReferenceEquals(state.Preset, preset)
                || state.Preset.Kinds != preset.Kinds
                || state.Preset.Id != preset.Id
                || !state.Preset.Id.SequenceEqual("shared-definition"u8)
                || state.Preset.Kinds[0] != new ItemKind(1, 2, 2)
                || state.Preset.Area != 5
            )
                throw new InvalidOperationException("An observation copied or changed its preset.");
        }
        if (
            !initial.Remaining.SequenceEqual([2, 1, 0])
            || !second.Remaining.SequenceEqual([0, 1, 0])
            || !complete.IsComplete
            || first.Remaining != miss.Remaining
        )
            throw new InvalidOperationException("Shared definitions changed the remaining counts.");
    }

    [Test]
    public async Task ValidatedRecoveryMatchesSequentialObservationWithoutChangingItsSource()
    {
        var preset = new Preset("fused-recovery"u8, new(1, 2, 2), new(1, 2, 1), new(1, 1, 0));
        var first = new Placement(0, 3);
        var state = new PublicState(preset).Observe(0, first).Observe(8, null);
        foreach (
            var (cell, item) in new (int, Placement?)[]
            {
                (1, first),
                (2, new Placement(0, 12)),
                (9, new Placement(1, 3UL << 9)),
                (44, null),
            }
        )
        {
            var expected = state.Observe(cell, item).RecoverAll();
            bool discovery = state.ValidateObservation(cell, item);
            var actual = state.ObserveValidated(cell, item, discovery, recover: true);
            await Assert.That(actual.ValueEquals(expected)).IsTrue();
            await Assert.That(actual.Remaining.SequenceEqual(expected.Remaining)).IsTrue();
            await Assert.That(actual.KnownUnopened).IsEqualTo(0UL);
            await Assert.That(state.Opened).IsEqualTo(1UL | (1UL << 8));
            await Assert.That(state.Discovered.Length).IsEqualTo(1);
        }
    }

    [Test]
    public void RemainingCountsStayImmutableAtTheLargestCountDomains()
    {
        foreach (int[] counts in new int[][] { [45, 0, 0], [15, 15, 15], [0, 0, 0] })
        {
            var preset = new Preset(
                "counts"u8,
                new(1, 1, counts[0]),
                new(1, 1, counts[1]),
                new(1, 1, counts[2])
            );
            var state = new PublicState(preset);
            int[] expected = (int[])counts.Clone();
            int cell = 0;
            for (int kind = 0; kind < 3; kind++)
            for (int found = 0; found < counts[kind]; found++)
            {
                var prior = state;
                var priorCounts = prior.Remaining.ToArray();
                state = state.Observe(cell, new Placement(kind, 1UL << cell));
                cell++;
                expected[kind]--;
                if (
                    !state.Remaining.SequenceEqual(expected)
                    || !prior.Remaining.SequenceEqual(priorCounts)
                )
                    throw new InvalidOperationException(
                        "Shared count storage changed a state or its predecessor."
                    );
                var rebuilt = new PublicState(preset, state.Opened, state.Discovered);
                if (state.Remaining != rebuilt.Remaining)
                    throw new InvalidOperationException(
                        "Equal count triples should share read-only storage."
                    );
            }
            if (!state.IsComplete || state.RemainingCount != 0)
                throw new InvalidOperationException("The maximum-count board did not finish.");
        }
    }

    [Test]
    public void IncrementalDiscoveryMatchesValidatedConstructionInEveryOrder()
    {
        var preset = new Preset("incremental"u8, new(1, 1, 2), new(1, 1, 1), new(1, 1, 1));
        Placement[] items = [new(0, 1), new(2, 2), new(0, 4), new(1, 8)];
        for (int a = 0; a < 4; a++)
        for (int b = 0; b < 4; b++)
        for (int c = 0; c < 4; c++)
        for (int d = 0; d < 4; d++)
        {
            if (a == b || a == c || a == d || b == c || b == d || c == d)
                continue;
            var state = new PublicState(preset);
            var found = new List<Placement>();
            foreach (int i in new[] { a, b, c, d })
            {
                var old = state;
                state = state.Observe(i, items[i]);
                found.Add(items[i]);
                var expected = new PublicState(preset, state.Opened, found.ToArray());
                if (
                    !state.ValueEquals(expected)
                    || !state.Remaining.SequenceEqual(expected.Remaining)
                    || old.Discovered.Length != found.Count - 1
                )
                    throw new InvalidOperationException(
                        "Incremental discovery changed canonical state or its parent."
                    );
            }
        }
        var emptyKind = new PublicState(preset).Observe(1, items[1]);
        try
        {
            emptyKind.Observe(4, new Placement(2, 16));
            throw new InvalidOperationException("Exhausted kind accepted a discovery.");
        }
        catch (ArgumentException) { }
        ulong[] owned = Cells.Placements(1, 2);
        ulong first = owned[0];
        owned[0] = 0;
        if (Cells.Placements(1, 2)[0] != first)
            throw new InvalidOperationException(
                "Placement factory exposed shared mutable storage."
            );
    }

    [Test]
    public async Task PresetIdsRejectEmptyWhitespaceAndMalformedUtf8()
    {
        foreach (
            byte[] id in new byte[][]
            {
                [],
                " \t\r\n"u8.ToArray(),
                "\u00A0\u2003\u3000"u8.ToArray(),
                [0xFF],
                [0xC0, 0xAF],
                [0xE2, 0x82],
                [0xED, 0xA0, 0x80],
            }
        )
            await Assert
                .That(() => new Preset(id, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0)))
                .Throws<ArgumentException>();
    }

    [Test]
    public async Task HitRevealsButDoesNotOpenTheRestOfTheItem()
    {
        var preset = new Preset("tiny"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        var controller = new GameController(preset, [new Placement(0, 3)]);
        await Assert.That(controller.ReleaseCompletedBoard).Throws<InvalidOperationException>();
        var hit = controller.Open(0);
        await Assert.That(hit.After.Opened).IsEqualTo(1UL);
        await Assert.That(hit.After.Revealed).IsEqualTo(3UL);
        await Assert.That(hit.After.KnownUnopened).IsEqualTo(2UL);
        await Assert.That(hit.After.RemainingCount).IsEqualTo(0);
        await Assert.That(hit.After.IsComplete).IsFalse();
        await Assert.That(hit.IsDiscovery).IsTrue();
        var recovery = controller.Open(1);
        await Assert.That(recovery.IsRecovery).IsTrue();
        await Assert.That(recovery.IsDiscovery).IsFalse();
        await Assert.That(recovery.After.IsComplete).IsTrue();
        controller.ReleaseCompletedBoard();
        controller.ReleaseCompletedBoard();
        await Assert.That(() => controller.Open(2)).Throws<InvalidOperationException>();
        await Assert
            .That(recovery.After.Generation)
            .IsEqualTo(preset.Area + recovery.After.EmptyOpens);
    }

    [Test]
    public async Task EmptyAndRecoveredCellsPartitionThePublicBoard()
    {
        var preset = new Preset("tiny"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        var initial = new PublicState(preset);
        var missed = initial.Observe(8, null);
        var hit = missed.Observe(0, new Placement(0, 3));
        await Assert.That(initial.Opened).IsEqualTo(0UL);
        await Assert.That(missed.Empty).IsEqualTo(1UL << 8);
        await Assert.That(hit.EmptyOpens).IsEqualTo(1);
        await Assert.That(hit.Opened | hit.KnownUnopened | hit.Unknown).IsEqualTo(Cells.All);
        await Assert.That(hit.RecoverAll().Generation).IsEqualTo(3);
        await Assert.That(hit.RecoverAll().IsComplete).IsTrue();
    }

    [Test]
    public async Task KindAndPartitionArePartOfPublicStateIdentity()
    {
        var preset = new Preset("partitions"u8, new(1, 2, 2), new(1, 2, 2), new(1, 1, 0));
        ulong region = Cells.Rectangle(0, 0, 2, 2);
        var horizontal = new PublicState(
            preset,
            region,
            [new(0, Cells.Rectangle(0, 0, 1, 2)), new(0, Cells.Rectangle(1, 0, 1, 2))]
        );
        var vertical = new PublicState(
            preset,
            region,
            [new(0, Cells.Rectangle(0, 0, 2, 1)), new(0, Cells.Rectangle(0, 1, 2, 1))]
        );
        var otherKind = new PublicState(
            preset,
            region,
            [new(1, Cells.Rectangle(0, 0, 1, 2)), new(1, Cells.Rectangle(1, 0, 1, 2))]
        );
        await Assert.That(horizontal.Revealed).IsEqualTo(vertical.Revealed);
        await Assert.That(horizontal.ValueEquals(vertical)).IsFalse();
        await Assert.That(horizontal.ValueEquals(otherKind)).IsFalse();
        await Assert
            .That(
                horizontal.ValueEquals(
                    new(preset, region, horizontal.Discovered.ToArray().Reverse().ToArray())
                )
            )
            .IsTrue();
    }

    [Test]
    public async Task PlacementsDeduplicateSquareRotationAndKeepCoordinates()
    {
        await Assert.That(Cells.Placements(2, 2).Length).IsEqualTo(32);
        await Assert.That(Cells.Placements(1, 2).Length).IsEqualTo(76);
        await Assert.That(Cells.Placements(1, 2).SequenceEqual(Cells.Placements(2, 1))).IsTrue();
        await Assert
            .That(
                Presets
                    .All.ToArray()
                    .Select(p => p.Area)
                    .SequenceEqual([25, 25, 31, 31, 32, 31, 30])
            )
            .IsTrue();
    }

    [Test]
    public async Task InputsAndContradictoryObservationsAreRejected()
    {
        var preset = new Preset("tiny"u8, new(1, 2, 1), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset).Observe(0, new Placement(0, 3));
        await Assert
            .That(() => new PublicState(preset, 1UL << 45))
            .Throws<ArgumentOutOfRangeException>();
        await Assert
            .That(() => new PublicState(preset, 0, [new(0, 3)]))
            .Throws<ArgumentException>();
        await Assert
            .That(() => state.Observe(0, new Placement(0, 3)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => state.Observe(1, null)).Throws<ArgumentException>();
        await Assert.That(() => state.Observe(1, new Placement(0, 6))).Throws<ArgumentException>();
        await Assert
            .That(() => new PublicState(preset).Observe(0, null).Observe(1, new Placement(0, 3)))
            .Throws<ArgumentException>();
        await Assert.That(() => new GameController(preset, [])).Throws<ArgumentException>();
        await Assert
            .That(() => new Preset("oversized"u8, new(1, 1, 46), new(1, 1, 0), new(1, 1, 0)))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task ReadOnlyViewsKeepOwnedInputsAndShareUnchangedState()
    {
        ItemKind[] kinds = [new(1, 2, 2), new(1, 1, 0), new(1, 1, 0)];
        byte[] id = "owned"u8.ToArray();
        var preset = new Preset(id, kinds);
        id[0] = (byte)'x';
        kinds[0] = new(1, 1, 4);
        Placement[] discovered = [new(0, 3)];
        var state = new PublicState(preset, 1, discovered);
        discovered[0] = new(0, 12);
        var miss = state.Observe(8, null);
        var recovery = state.Observe(1, new Placement(0, 3));
        bool shared =
            state.Discovered == miss.Discovered
            && state.Discovered == recovery.Discovered
            && state.Remaining == miss.Remaining
            && state.Remaining == recovery.Remaining;
        var nextHit = recovery.Observe(2, new Placement(0, 12));
        await Assert.That(preset.Id.SequenceEqual("owned"u8)).IsTrue();
        await Assert.That(preset.Kinds[0]).IsEqualTo(new ItemKind(1, 2, 2));
        await Assert.That(state.Discovered[0]).IsEqualTo(new Placement(0, 3));
        await Assert.That(shared).IsTrue();
        await Assert.That(state.Remaining[0]).IsEqualTo(1);
        await Assert.That(nextHit.Remaining[0]).IsEqualTo(0);
        await Assert.That(state.Discovered.Length).IsEqualTo(1);
        await Assert.That(nextHit.Discovered.Length).IsEqualTo(2);
    }

    [Test]
    public async Task RectangleValidationMatchesEveryShapeAndRejectsHoles()
    {
        for (int height = 1; height <= Cells.Rows; height++)
        for (int width = 1; width <= Cells.Columns; width++)
        {
            var preset = new Preset("shape"u8, new(height, width, 1), new(1, 1, 0), new(1, 1, 0));
            foreach (ulong mask in Cells.Placements(height, width))
                preset.Validate(new(0, mask));
        }
        var square = new Preset("square"u8, new(2, 2, 1), new(1, 1, 0), new(1, 1, 0));
        await Assert
            .That(() => square.Validate(new(0, Cells.Rectangle(0, 0, 2, 2) & ~2UL)))
            .Throws<ArgumentException>();
        await Assert.That(() => square.Validate(new(0, 0))).Throws<ArgumentException>();
        await Assert.That(() => square.Validate(new(0, 1UL << 45))).Throws<ArgumentException>();
    }
}
