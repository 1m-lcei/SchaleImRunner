using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class CellIndicesTests
{
    [Test]
    public async Task EnumerationPreservesAscendingBitsAndIndependentCursors()
    {
        foreach (ulong mask in new[] { 0UL, 1UL, 1UL << 44, 0x155555555555UL, Cells.All })
        {
            ulong reconstructed = 0;
            int previous = -1;
            var indices = Cells.Indices(mask);
            foreach (int cell in indices)
            {
                if (cell <= previous || (mask & (1UL << cell)) == 0)
                    throw new InvalidOperationException(
                        "Indices must enumerate ascending set bits."
                    );
                reconstructed |= 1UL << cell;
                previous = cell;
            }
            await Assert.That(reconstructed).IsEqualTo(mask);
            var first = indices.GetEnumerator();
            var second = indices.GetEnumerator();
            await Assert.That(first.MoveNext()).IsEqualTo(second.MoveNext());
            await Assert.That(first.Current).IsEqualTo(second.Current);
        }
        await Assert.That(() => Cells.Indices(1UL << 45)).Throws<ArgumentOutOfRangeException>();
    }
}
