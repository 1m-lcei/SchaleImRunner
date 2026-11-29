using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class PosteriorKeyTests
{
    [Test]
    public async Task PackedRemainingCountsKeepEveryPosteriorDimensionDistinct()
    {
        var preset = new Preset("key"u8, new(1, 1, 45), new(256, 999, 0), new(500, 300, 0));
        var equivalent = new Preset(
            "other-id"u8,
            new(1, 1, 45),
            new(256, 999, 0),
            new(500, 300, 0)
        );
        var differentShape = new Preset("key"u8, new(1, 1, 45), new(512, 999, 0), new(500, 300, 0));
        var otherKind = new Preset("key"u8, new(1, 1, 0), new(1, 1, 45), new(500, 300, 0));
        var key = PosteriorKey.From(new(preset));
        await Assert.That(key).IsEqualTo(PosteriorKey.From(new(equivalent)));
        await Assert.That(key == PosteriorKey.From(new(differentShape))).IsFalse();
        await Assert.That(key == PosteriorKey.From(new(otherKind))).IsFalse();
        await Assert.That(key == PosteriorKey.From(new(preset, 1UL << 44))).IsFalse();
        var counts0 = new Preset("counts"u8, new(1, 1, 45), new(1, 1, 0), new(1, 1, 0));
        var counts1 = new Preset("counts"u8, new(1, 1, 0), new(1, 1, 45), new(1, 1, 0));
        var counts2 = new Preset("counts"u8, new(1, 1, 0), new(1, 1, 0), new(1, 1, 45));
        var key0 = PosteriorKey.From(new(counts0));
        var key1 = PosteriorKey.From(new(counts1));
        var key2 = PosteriorKey.From(new(counts2));
        await Assert.That(key0 == key1 || key0 == key2 || key1 == key2).IsFalse();
        var before = new PublicState(preset);
        var after = before.Observe(0, new Placement(0, 1));
        // An opened miss and a discovered singleton leave the same unknown cells but different counts.
        await Assert.That(before.Observe(0, null).Unknown).IsEqualTo(after.Unknown);
        await Assert
            .That(PosteriorKey.From(before.Observe(0, null)) == PosteriorKey.From(after))
            .IsFalse();
    }
}
