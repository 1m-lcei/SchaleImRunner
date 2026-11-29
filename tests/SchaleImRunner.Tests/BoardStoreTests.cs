using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Tests;

public class BoardStoreTests
{
    [Test]
    public async Task BoardStoreAcceptsPlansAboveTheFormerFixedIndexCapacityWithoutGeneratingBoards()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 1_048_577);
        try
        {
            using var store = Factory.Create(path, plan, [sampler]);
            await Assert.That(store.Count).IsEqualTo(0);
            var receipt = store.Commit();
            bool shared = receipt.Hash == store.Commit().Hash;
            await Assert.That(shared).IsTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task EveryBoardWriteBoundaryIsFailClosedAndRecoverableOnlyAfterFooter()
    {
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 2);
        UInt128 rank = plan.DrawRank(0, 0, sampler.Total);
        foreach (var stage in Enum.GetValues<BoardWriteStage>())
        {
            if (stage < BoardWriteStage.BeforePayloadWrite)
                continue;
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
            string? tail = null;
            try
            {
                var injecting = new BoardStoreFactory(
                    NullLogger<BoardStore>.Instance,
                    TimeProvider.System
                )
                {
                    Fault = current =>
                    {
                        if (current == stage)
                            throw new IOException("Injected board write failure.");
                    },
                };
                using (var store = injecting.Create(path, plan, [sampler]))
                {
                    store.Append(0, 0, rank, sampler.Unrank(rank));
                    await Assert.That(() => store.Commit()).Throws<IOException>();
                    await Assert
                        .That(store.Count)
                        .IsEqualTo(stage == BoardWriteStage.AfterPublish ? 1 : 0);
                    await Assert
                        .That(() => store.Append(0, 0, rank, sampler.Unrank(rank)))
                        .Throws<InvalidOperationException>();
                    await Assert.That(() => store.Commit()).Throws<InvalidOperationException>();
                }
                using var resumed = Factory.Resume(path, plan, [sampler]);
                tail = resumed.PreservedTailPath;
                int expected = stage >= BoardWriteStage.AfterFooterWrite ? 1 : 0;
                await Assert.That(resumed.Count).IsEqualTo(expected);
                if (expected == 1)
                    await Assert.That(resumed.Read(0).Rank).IsEqualTo(rank);
                else if (stage > BoardWriteStage.BeforePayloadWrite)
                    await Assert.That(File.Exists(tail)).IsTrue();
            }
            finally
            {
                File.Delete(path);
                if (tail is not null)
                    File.Delete(tail);
            }
        }
    }

    [Test]
    public async Task HeaderFaultNeverReturnsAStoreAndAnIncompleteHeaderCannotResume()
    {
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 2);
        foreach (var stage in Enum.GetValues<BoardWriteStage>())
        {
            if (stage >= BoardWriteStage.BeforePayloadWrite)
                continue;
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
            try
            {
                var injecting = new BoardStoreFactory(
                    NullLogger<BoardStore>.Instance,
                    TimeProvider.System
                )
                {
                    Fault = current =>
                    {
                        if (current == stage)
                            throw new IOException("Injected board header failure.");
                    },
                };
                await Assert
                    .That(() => injecting.Create(path, plan, [sampler]))
                    .Throws<IOException>();
                if (stage == BoardWriteStage.BeforeHeaderWrite)
                    await Assert
                        .That(() => Factory.Resume(path, plan, [sampler]))
                        .Throws<EndOfStreamException>();
                else
                {
                    using var resumed = Factory.Resume(path, plan, [sampler]);
                    await Assert.That(resumed.Count).IsEqualTo(0);
                }
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    private static readonly BoardStoreFactory Factory = new(
        NullLogger<BoardStore>.Instance,
        TimeProvider.System
    );

    private static Preset Tiny() => new("tiny"u8, new(1, 1, 1), new(1, 1, 0), new(1, 1, 0));

    [Test]
    public async Task RecordHashSurvivesDifferentCommitWidthsAndResume()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        string other = path + ".other";
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 3);
        try
        {
            byte[] expected;
            using (var store = Factory.Create(path, plan, [sampler]))
            {
                await Assert.That(store.Commit().Sequence).IsEqualTo(-1);
                for (int ordinal = 0; ordinal < 2; ordinal++)
                {
                    UInt128 rank = plan.DrawRank(0, ordinal, sampler.Total);
                    store.Append(0, ordinal, rank, sampler.Unrank(rank));
                    await Assert.That(store.Commit().Sequence).IsEqualTo(ordinal);
                }
                await Assert.That(store.Read(1).CommitSequence).IsEqualTo(1);
                expected = store.Read(1).ContentHash.ToArray();
            }
            using (var store = Factory.Create(other, plan, [sampler]))
            {
                for (int ordinal = 0; ordinal < 2; ordinal++)
                {
                    UInt128 rank = plan.DrawRank(0, ordinal, sampler.Total);
                    store.Append(0, ordinal, rank, sampler.Unrank(rank));
                }
                store.Commit();
                await Assert.That(store.Read(1).CommitSequence).IsEqualTo(0);
                await Assert.That(store.Read(1).ContentHash.SequenceEqual(expected)).IsTrue();
            }
            using var resumed = Factory.Resume(path, plan, [sampler]);
            await Assert.That(resumed.Read(1).CommitSequence).IsEqualTo(1);
            await Assert.That(resumed.Read(1).ContentHash.SequenceEqual(expected)).IsTrue();
            await Assert.That(resumed.Commit().Sequence).IsEqualTo(1);
        }
        finally
        {
            File.Delete(path);
            File.Delete(other);
        }
    }

    [Test]
    public async Task StackEncodingPreservesVersionOneRecordBytesAndCallerPlacementOrder()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        var preset = new Preset("stack-record"u8, new(1, 1, 2), new(1, 1, 0), new(1, 1, 0));
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 1);
        UInt128 rank = plan.DrawRank(0, 0, sampler.Total);
        Placement[] placements = sampler.Unrank(rank);
        Array.Sort(placements, (a, b) => b.Mask.CompareTo(a.Mask));
        Placement[] original = placements.ToArray();
        try
        {
            long headerLength;
            using (var store = Factory.Create(path, plan, [sampler]))
            {
                headerLength = new FileInfo(path).Length;
                store.Append(0, 0, rank, placements);
                store.Commit();
                await Assert.That(placements.AsSpan().SequenceEqual(original)).IsTrue();
                await Assert
                    .That(store.Read(0).Placements[0].Mask < store.Read(0).Placements[1].Mask)
                    .IsTrue();
            }
            byte[] content = new byte[28 + placements.Length * 12];
            BinaryPrimitives.WriteUInt64LittleEndian(content.AsSpan(8), (ulong)rank);
            BinaryPrimitives.WriteUInt64LittleEndian(content.AsSpan(16), (ulong)(rank >> 64));
            BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(24), placements.Length);
            Placement[] sorted = placements.OrderBy(p => p.Kind).ThenBy(p => p.Mask).ToArray();
            for (int i = 0; i < sorted.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(
                    content.AsSpan(28 + i * 12),
                    sorted[i].Kind
                );
                BinaryPrimitives.WriteUInt64LittleEndian(
                    content.AsSpan(32 + i * 12),
                    sorted[i].Mask
                );
            }
            byte[] bytes = File.ReadAllBytes(path);
            int start = checked((int)headerLength) + 52;
            await Assert
                .That(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start)))
                .IsEqualTo(content.Length);
            await Assert
                .That(bytes.AsSpan(start + 4, content.Length).SequenceEqual(content))
                .IsTrue();
            await Assert
                .That(
                    bytes
                        .AsSpan(start + 4 + content.Length, 32)
                        .SequenceEqual(SHA256.HashData(content))
                )
                .IsTrue();

            // Recomputed outer hashes must not hide a corrupt inner record measurement.
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(start + 4 + 24), 1);
            SHA256
                .HashData(bytes.AsSpan(start + 4, content.Length))
                .CopyTo(bytes, start + 4 + content.Length);
            int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(
                bytes.AsSpan(checked((int)headerLength) + 8)
            );
            byte[] digest = SHA256.HashData(
                bytes.AsSpan(checked((int)headerLength), 52 + payloadLength)
            );
            digest.CopyTo(bytes, checked((int)headerLength) + 52 + payloadLength);
            digest.CopyTo(bytes, bytes.Length - 32);
            File.WriteAllBytes(path, bytes);
            await Assert
                .That(() => Factory.Resume(path, plan, [sampler]))
                .Throws<InvalidDataException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task InterruptedFooterIsPreservedWithoutAcknowledgingTheChunk()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        string? tail = null;
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 3);
        try
        {
            long headerLength;
            using (var store = Factory.Create(path, plan, [sampler]))
            {
                headerLength = new FileInfo(path).Length;
                UInt128 rank = plan.DrawRank(0, 0, sampler.Total);
                store.Append(0, 0, rank, sampler.Unrank(rank));
                store.Commit();
            }
            using (var interrupted = new FileStream(path, FileMode.Open, FileAccess.Write))
                interrupted.SetLength(interrupted.Length - 1);
            using var recovered = Factory.Resume(path, plan, [sampler]);
            tail = recovered.PreservedTailPath;
            await Assert.That(recovered.Count).IsEqualTo(0);
            await Assert.That(new FileInfo(path).Length).IsEqualTo(headerLength);
            await Assert.That(File.Exists(tail)).IsTrue();
        }
        finally
        {
            File.Delete(path);
            if (tail is not null)
                File.Delete(tail);
        }
    }

    [Test]
    public async Task AutoCommits128AndRejectsCorruptPayload()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 129);
        try
        {
            long headerLength;
            using (var store = Factory.Create(path, plan, [sampler]))
            {
                headerLength = new FileInfo(path).Length;
                for (int ordinal = 0; ordinal < 128; ordinal++)
                {
                    UInt128 rank = plan.DrawRank(0, ordinal, sampler.Total);
                    store.Append(0, ordinal, rank, sampler.Unrank(rank));
                }
                await Assert.That(store.Count).IsEqualTo(128);
                await Assert.That(store.Read(127).Ordinal).IsEqualTo(127);
            }
            using (var corrupt = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                corrupt.Position = headerLength + 52 + 4;
                corrupt.WriteByte(255);
            }
            await Assert
                .That(() => Factory.Resume(path, plan, [sampler]))
                .Throws<InvalidDataException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task CommitsAndResumesOnlyDurableBoards()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 3);
        UInt128 rank0 = plan.DrawRank(0, 0, sampler.Total);
        UInt128 rank1 = plan.DrawRank(0, 1, sampler.Total);
        try
        {
            using (var store = Factory.Create(path, plan, [sampler]))
            {
                store.Append(0, 0, rank0, sampler.Unrank(rank0));
                await Assert.That(store.Count).IsEqualTo(0);
                await Assert.That(store.Commit().BoardCount).IsEqualTo(1);
                store.Append(0, 1, rank1, sampler.Unrank(rank1));
            }
            using var resumed = Factory.Resume(path, plan, [sampler]);
            await Assert.That(resumed.Count).IsEqualTo(1);
            await Assert.That(resumed.Read(0).Rank).IsEqualTo(rank0);
            resumed.Append(0, 1, rank1, sampler.Unrank(rank1));
            resumed.Commit();
            await Assert.That(resumed.Count).IsEqualTo(2);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task RejectsDuplicateOrderWrongRankAndWrongPlan()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 3);
        UInt128 rank0 = plan.DrawRank(0, 0, sampler.Total);
        UInt128 rank1 = plan.DrawRank(0, 1, sampler.Total);
        try
        {
            using (var store = Factory.Create(path, plan, [sampler]))
            {
                await Assert
                    .That(() => store.Append(0, 0, 1, sampler.Unrank(0)))
                    .Throws<InvalidDataException>();
                store.Append(0, 0, rank0, sampler.Unrank(rank0));
                await Assert
                    .That(() => store.Append(0, 0, rank0, sampler.Unrank(rank0)))
                    .Throws<ArgumentException>();
                store.Commit();
            }
            await Assert
                .That(() => Factory.Resume(path, new BoardPlan(43, [preset], 3), [sampler]))
                .Throws<InvalidDataException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task PreservesInterruptedTailBeforeTruncatingAndRejectsCommittedCorruption()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".boards");
        string? tail = null;
        var preset = Tiny();
        var sampler = new CompiledSampler(preset);
        var plan = new BoardPlan(42, [preset], 3);
        UInt128 rank0 = plan.DrawRank(0, 0, sampler.Total);
        UInt128 rank1 = plan.DrawRank(0, 1, sampler.Total);
        try
        {
            using (var store = Factory.Create(path, plan, [sampler]))
            {
                store.Append(0, 0, rank0, sampler.Unrank(rank0));
                store.Commit();
            }
            long committedLength = new FileInfo(path).Length;
            byte[] interrupted = "BRDCH001 interrupted payload"u8.ToArray();
            using (var append = new FileStream(path, FileMode.Append))
                append.Write(interrupted);
            using (var store = Factory.Resume(path, plan, [sampler]))
            {
                tail = store.PreservedTailPath;
                await Assert.That(store.Count).IsEqualTo(1);
                await Assert.That(new FileInfo(path).Length).IsEqualTo(committedLength);
                await Assert.That(File.ReadAllBytes(tail!).SequenceEqual(interrupted)).IsTrue();
            }
            using (var corrupt = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
            {
                corrupt.Position = committedLength - 40;
                corrupt.WriteByte(0);
            }
            await Assert
                .That(() => Factory.Resume(path, plan, [sampler]))
                .Throws<InvalidDataException>();
            await Assert.That(new FileInfo(path).Length).IsEqualTo(committedLength);
        }
        finally
        {
            File.Delete(path);
            if (tail is not null)
                File.Delete(tail);
        }
    }
}
