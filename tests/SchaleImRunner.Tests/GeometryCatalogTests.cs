using System.Numerics;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class GeometryCatalogTests
{
    [Test]
    public async Task SamplersAndWorkersShareOneImmutableGeometryPerPreset()
    {
        var preset = new Preset("shared-geometry"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));
        var first = new CompiledSampler(preset, 7);
        var second = new CompiledSampler(preset, 3);
        using var left = new WorkerArena();
        using var right = new WorkerArena();
        left.Begin();
        right.Begin();
        try
        {
            await Assert.That(ReferenceEquals(first.Geometry, second.Geometry)).IsTrue();
            await Assert.That(ReferenceEquals(first.Geometry, left.Geometry(preset))).IsTrue();
            await Assert.That(ReferenceEquals(first.Geometry, right.Geometry(preset))).IsTrue();
        }
        finally
        {
            left.Reset();
            right.Reset();
        }
    }

    [Test]
    public void SharedPolicyAnchorsPreserveFilteredLegacyOrder()
    {
        for (int height = 1; height <= Cells.Rows; height++)
        for (int width = 1; width <= Cells.Columns; width++)
        {
            var preset = new Preset(
                "anchor-order"u8,
                new(height, width, 1),
                new(1, 2, 0),
                new(2, 1, 0)
            );
            var geometry = new GeometryCatalog(preset);
            foreach (
                ulong unknown in new[]
                {
                    Cells.All,
                    Cells.All & ~0b10101UL,
                    Cells.All & ~(1UL << 22),
                }
            )
                for (int position = 0; position < Cells.Count; position++)
                {
                    var original = geometry.AtAnchor(position).ToArray();
                    var expected = original
                        .Where(id =>
                            (geometry.Placements[id].Mask & unknown) == geometry.Placements[id].Mask
                        )
                        .ToList();
                    expected.Sort(
                        (a, b) =>
                        {
                            var pa = geometry.Placements[a];
                            var pb = geometry.Placements[b];
                            int kind = pa.Kind.CompareTo(pb.Kind);
                            return kind != 0 ? kind : Orientation(pa).CompareTo(Orientation(pb));
                        }
                    );
                    var actual = geometry
                        .AtPolicyAnchor(position)
                        .ToArray()
                        .Where(id =>
                            (geometry.Placements[id].Mask & unknown) == geometry.Placements[id].Mask
                        );
                    if (!expected.SequenceEqual(actual))
                        throw new InvalidOperationException(
                            "Cached policy anchor order differs from filtered legacy order."
                        );
                    if (!original.SequenceEqual(geometry.AtAnchor(position).ToArray()))
                        throw new InvalidOperationException("Public anchor order changed.");
                }

            int Orientation(Placement p)
            {
                int first = Cells.First(p.Mask),
                    last = 63 - BitOperations.LeadingZeroCount(p.Mask);
                return
                    last / Cells.Columns - first / Cells.Columns + 1 == preset.Kinds[p.Kind].Height
                    ? 0
                    : 1;
            }
        }
    }
}
