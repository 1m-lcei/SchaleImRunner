using System.Runtime.CompilerServices;
using SchaleImRunner.Inference;

namespace SchaleImRunner.Tests;

public class ObservationMemoTests
{
    [Test]
    public async Task PackedCountAndIndexRoundTripIndependentlyInSixteenBytes()
    {
        await Assert.That(Unsafe.SizeOf<ObservationMemo>()).IsEqualTo(16);
        var empty = default(ObservationMemo);
        await Assert.That(empty.Count).IsEqualTo((UInt128)0);
        await Assert.That(empty.Index).IsEqualTo(0);
        UInt128[] counts =
        [
            0,
            1,
            ulong.MaxValue,
            (UInt128)1 << 64,
            (UInt128)1 << 95,
            ((UInt128)1 << 96) - 1,
        ];
        foreach (UInt128 count in counts)
        {
            var memo = new ObservationMemo(count);
            await Assert.That(memo.Count).IsEqualTo(count);
            await Assert.That(memo.Index).IsEqualTo(0);
            foreach (int index in new[] { int.MinValue, -1, 0, int.MaxValue })
            {
                memo.Index = index;
                await Assert.That(memo.Index).IsEqualTo(index);
                await Assert.That(memo.Count).IsEqualTo(count);
            }
        }
    }

    [Test]
    public async Task CountsOutsideNinetySixBitsAreRejected()
    {
        foreach (UInt128 count in new[] { (UInt128)1 << 96, UInt128.MaxValue })
            await Assert.That(() => new ObservationMemo(count)).Throws<OverflowException>();
    }
}
