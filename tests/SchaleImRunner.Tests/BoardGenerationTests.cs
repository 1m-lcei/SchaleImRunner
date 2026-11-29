using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Tests;

public class BoardGenerationTests
{
    [Test]
    public void AllPresetCountsAndBoardsAreIndependentOfScheduling()
    {
        ulong[] totals =
        [
            3472683772,
            10954660,
            2662809982,
            16921054,
            1361335421122,
            2037308151326,
            42399816,
        ];
        var plan = new BoardPlan(1, Presets.All, 128);
        for (int index = 0; index < totals.Length; index++)
            CheckPreset(plan, index, totals[index]);
    }

    private static void CheckPreset(BoardPlan plan, int index, ulong expected)
    {
        var sampler = new CompiledSampler(plan.Presets[index]);
        Check(
            sampler.Total == expected,
            "Full-board total differs from the independent count oracle."
        );
        Check(sampler.Graph.UsesUInt64, "These seven domains fit UInt64.");
        byte[][] baseline = Generate(1, 1, false);
        foreach (int workers in new[] { 1, 8 })
        foreach (int width in new[] { 1, 32, 128 })
        foreach (bool reverse in new[] { false, true })
        {
            byte[][] actual = Generate(workers, width, reverse);
            for (int ordinal = 0; ordinal < actual.Length; ordinal++)
                Check(
                    actual[ordinal].AsSpan().SequenceEqual(baseline[ordinal]),
                    "Scheduling changed a typed board hash."
                );
        }
        Check(sampler.Rank(sampler.Unrank(0)) == 0, "First rank failed.");
        Check(
            sampler.Rank(sampler.Unrank(sampler.Total - 1)) == sampler.Total - 1,
            "Last rank failed."
        );

        byte[][] Generate(int workers, int width, bool reverse)
        {
            byte[][] result = new byte[plan.BoardsPerPreset][];
            int[] ordinals = Enumerable.Range(0, result.Length).ToArray();
            if (reverse)
                Array.Reverse(ordinals);
            foreach (int[] batch in ordinals.Chunk(width))
                Parallel.ForEach(
                    batch,
                    new ParallelOptions { MaxDegreeOfParallelism = workers },
                    ordinal =>
                    {
                        UInt128 rank = plan.DrawRank(index, ordinal, sampler.Total);
                        var board = sampler.Unrank(rank);
                        Check(sampler.Rank(board) == rank, "Sample rank round trip failed.");
                        _ = new GameController(sampler.Preset, board);
                        byte[] payload = new byte[checked(20 + board.Length * 12)];
                        BinaryPrimitives.WriteInt32LittleEndian(payload, ordinal);
                        BinaryPrimitives.WriteUInt128LittleEndian(payload.AsSpan(4), rank);
                        int offset = 20;
                        foreach (var placement in board)
                        {
                            BinaryPrimitives.WriteInt32LittleEndian(
                                payload.AsSpan(offset),
                                placement.Kind
                            );
                            BinaryPrimitives.WriteUInt64LittleEndian(
                                payload.AsSpan(offset + 4),
                                placement.Mask
                            );
                            offset += 12;
                        }
                        result[ordinal] = SHA256.HashData(payload);
                    }
                );
            return result;
        }
    }

    [Test]
    public void SeededRanksMatchIndependentSha256RejectionSampling()
    {
        const ulong seed = ulong.MaxValue;
        byte[] id = "備品𐀀"u8.ToArray();
        bool sawRetry = false,
            sawWideRank = false;
        foreach (long ordinal in new long[] { 0, 1, 128, long.MaxValue })
        foreach (
            UInt128 bound in new UInt128[]
            {
                1,
                3,
                ulong.MaxValue,
                (UInt128)1 << 64,
                ((UInt128)1 << 89) + 7,
                UInt128.MaxValue,
            }
        )
        {
            BigInteger limit = BigInteger.CreateChecked(bound);
            BigInteger range = BigInteger.One << (int)(limit - 1).GetBitLength();
            BigInteger rank;
            ulong counter = 0;
            do
            {
                using var bytes = new MemoryStream();
                using var writer = new BinaryWriter(bytes);
                writer.Write("schaleim/boards/v1"u8);
                writer.Write(seed);
                writer.Write(id.Length);
                writer.Write(id);
                writer.Write(ordinal);
                writer.Write(counter++);
                byte[] hash = SHA256.HashData(bytes.ToArray());
                rank =
                    new BigInteger(hash.AsSpan(0, 16), isUnsigned: true, isBigEndian: false)
                    % range;
            } while (rank >= limit);
            sawRetry |= counter > 1;
            sawWideRank |= rank > ulong.MaxValue;
            Check(
                OrdinalRandom.DrawRank(seed, id, ordinal, bound) == UInt128.CreateChecked(rank),
                "Rank differs from the v1 counter encoding."
            );
        }
        Check(
            sawRetry && sawWideRank,
            "Oracle inputs must exercise a retry and a rank above UInt64."
        );
    }

    [Test]
    public async Task PlanSharesItsRosterAndRejectsInvalidOrdinals()
    {
        var presets = Presets.All;
        var plan = new BoardPlan(1, presets, 128);
        await Assert.That(plan.Presets == presets).IsTrue();
        await Assert.That(() => plan.DrawRank(0, -1, 100)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => plan.DrawRank(0, 128, 100)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => plan.DrawRank(7, 0, 100)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => plan.DrawRank(0, 0, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert
            .That(() => new BoardPlan(1, [Presets.All[0], Presets.All[0]], 1))
            .Throws<ArgumentException>();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
