using System.Buffers.Binary;
using System.Security.Cryptography;
using SchaleImRunner.Model;

namespace SchaleImRunner.Execution;

public static class OrdinalRandom
{
    public static ReadOnlySpan<byte> Version => "sha256-counter128-rejection/v1"u8;
    public static ReadOnlySpan<byte> Domain => "schaleim/boards/v1"u8;

    public static UInt128 DrawRank(
        ulong rootSeed,
        ReadOnlySpan<byte> presetId,
        long ordinal,
        UInt128 exclusive
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfZero(exclusive);
        if (exclusive == 1)
            return 0;

        int length = checked(Domain.Length + 8 + 4 + presetId.Length + 8 + 8);
        Span<byte> input =
            length <= Cells.StackallocThreshold ? stackalloc byte[length] : new byte[length];
        Domain.CopyTo(input);
        Span<byte> fields = input[Domain.Length..];
        BinaryPrimitives.WriteUInt64LittleEndian(fields, rootSeed);
        BinaryPrimitives.WriteInt32LittleEndian(fields[8..], presetId.Length);
        presetId.CopyTo(fields[12..]);
        BinaryPrimitives.WriteInt64LittleEndian(input[^16..], ordinal);
        UInt128 mask = UInt128.MaxValue >> (int)UInt128.LeadingZeroCount(exclusive - 1);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        for (ulong counter = 0; ; counter = checked(counter + 1))
        {
            BinaryPrimitives.WriteUInt64LittleEndian(input[^8..], counter);
            SHA256.HashData(input, digest);
            UInt128 candidate = BinaryPrimitives.ReadUInt128LittleEndian(digest) & mask;
            if (candidate < exclusive)
                return candidate;
        }
    }
}
