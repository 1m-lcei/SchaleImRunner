using System.Buffers.Binary;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Tests;

public class JournalTests
{
    private static readonly EventJournalFactory Factory = new(
        NullLogger<EventJournal>.Instance,
        TimeProvider.System
    );

    private static string NewPath() => Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".events");

    [Test]
    public async Task CommitReceiptsShareHashesAndSurviveLaterCommits()
    {
        string path = NewPath();
        try
        {
            using var journal = Factory.Create(path, "identity"u8);
            var empty = journal.Commit();
            bool emptyShared = empty.Hash == journal.Commit().Hash;
            journal.Append("first"u8);
            var first = journal.Commit();
            byte[] expected = first.Hash.ToArray();
            bool shared = first.Hash == journal.LastHash && first.Hash == journal.Commit().Hash;
            journal.Append("second"u8);
            journal.Commit();
            await Assert.That(emptyShared && shared).IsTrue();
            await Assert.That(first.Hash.SequenceEqual(expected)).IsTrue();
            await Assert.That(first.Hash.SequenceEqual(journal.LastHash)).IsFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task EveryCommitBoundaryResumesOnlyACompleteFooter()
    {
        foreach (var stage in Enum.GetValues<JournalWriteStage>())
        {
            string path = NewPath();
            string? tail = null;
            try
            {
                var injecting = new EventJournalFactory(
                    NullLogger<EventJournal>.Instance,
                    TimeProvider.System
                )
                {
                    Fault = current =>
                    {
                        if (current == stage)
                            throw new IOException("Injected journal boundary failure.");
                    },
                };
                using (var journal = injecting.Create(path, "identity"u8))
                {
                    journal.Append("record"u8);
                    await Assert.That(() => journal.Commit()).Throws<IOException>();
                    await Assert
                        .That(() => journal.Append("next"u8))
                        .Throws<InvalidOperationException>();
                    await Assert.That(() => journal.Commit()).Throws<InvalidOperationException>();
                }
                using var resumed = Factory.Resume(path, "identity"u8);
                tail = resumed.PreservedTailPath;
                long expected = stage >= JournalWriteStage.AfterFooterWrite ? 1 : 0;
                await Assert.That(resumed.Count).IsEqualTo(expected);
                await Assert.That(resumed.ReadCommitted().LongCount()).IsEqualTo(expected);
                await Assert.That(resumed.Commit().Sequence).IsEqualTo(expected - 1);
                if (expected == 1)
                    await Assert
                        .That(resumed.ReadCommitted().Single().SequenceEqual("record"u8.ToArray()))
                        .IsTrue();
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
    public async Task StreamsCommittedRecordsAndDropsPendingOnDispose()
    {
        string path = NewPath();
        try
        {
            byte[] hash;
            using (var journal = Factory.Create(path, "identity"u8))
            {
                await Assert.That(journal.Commit().Sequence).IsEqualTo(-1L);
                for (int i = 0; i < 1024; i++)
                    journal.Append(BitConverter.GetBytes(i));
                await Assert.That(journal.Count).IsEqualTo(1024L);
                journal.Append("pending"u8);
                await Assert.That(journal.ReadCommitted().Count()).IsEqualTo(1024);
                hash = journal.LastHash.ToArray();
            }
            using var resumed = Factory.Resume(path, "identity"u8);
            await Assert.That(resumed.LastHash.SequenceEqual(hash)).IsTrue();
            int ordinal = 0;
            foreach (byte[] record in resumed.ReadCommitted())
                await Assert.That(BitConverter.ToInt32(record)).IsEqualTo(ordinal++);
            resumed.Append("last"u8);
            var receipt = resumed.Commit();
            await Assert.That(receipt.Sequence).IsEqualTo(1L);
            await Assert.That(receipt.RecordCount).IsEqualTo(1025L);
            await Assert.That(receipt.Hash.SequenceEqual(resumed.LastHash)).IsTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task BorrowedReadersKeepTheirCommittedBoundaryAndOwnedRecordsSurviveBufferReuse()
    {
        string path = NewPath();
        try
        {
            using var journal = Factory.Create(path, "identity"u8);
            void AppendChunk(int start, int width)
            {
                byte[] record = new byte[width];
                for (int i = start; i < start + 1024; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(record, i);
                    journal.Append(record);
                }
            }
            AppendChunk(0, 4);
            using var firstReader = journal.ReadCommittedMemory().GetEnumerator();
            await Assert.That(firstReader.MoveNext()).IsTrue();
            await Assert
                .That(BinaryPrimitives.ReadInt32LittleEndian(firstReader.Current.Span))
                .IsEqualTo(0);
            AppendChunk(1024, 513);
            AppendChunk(2048, 4);
            int firstCount = 1;
            while (firstReader.MoveNext())
                await Assert
                    .That(BinaryPrimitives.ReadInt32LittleEndian(firstReader.Current.Span))
                    .IsEqualTo(firstCount++);
            await Assert.That(firstCount).IsEqualTo(1024);

            int ordinal = 0;
            foreach (ReadOnlyMemory<byte> record in journal.ReadCommittedMemory())
            {
                await Assert.That(record.Length).IsEqualTo(ordinal is >= 1024 and < 2048 ? 513 : 4);
                await Assert
                    .That(BinaryPrimitives.ReadInt32LittleEndian(record.Span))
                    .IsEqualTo(ordinal++);
            }
            await Assert.That(ordinal).IsEqualTo(3072);
            using var owned = journal.ReadCommitted().GetEnumerator();
            await Assert.That(owned.MoveNext()).IsTrue();
            byte[] retained = owned.Current;
            while (owned.MoveNext()) { }
            await Assert.That(retained.AsSpan().SequenceEqual(new byte[4])).IsTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task RejectsIdentityVersionCommittedCorruptionAndDuplicateSequence()
    {
        string path = NewPath();
        try
        {
            using (var journal = Factory.Create(path, "identity"u8))
            {
                journal.Append("first"u8);
                journal.Commit();
            }
            byte[] original = File.ReadAllBytes(path);
            await Assert.That(() => Factory.Resume(path, "other"u8)).Throws<InvalidDataException>();
            foreach (
                int corruptOffset in new[]
                {
                    0,
                    40,
                    40 + 56 + 4,
                    original.Length - 40,
                    original.Length - 1,
                }
            )
            {
                byte[] corrupted = original.ToArray();
                corrupted[corruptOffset] ^= 255;
                File.WriteAllBytes(path, corrupted);
                await Assert
                    .That(() => Factory.Resume(path, "identity"u8))
                    .Throws<InvalidDataException>();
                await Assert.That(File.ReadAllBytes(path).SequenceEqual(corrupted)).IsTrue();
            }
            File.WriteAllBytes(path, original);
            using (var append = new FileStream(path, FileMode.Append))
                append.Write(original.AsSpan(40));
            long length = new FileInfo(path).Length;
            await Assert
                .That(() => Factory.Resume(path, "identity"u8))
                .Throws<InvalidDataException>();
            await Assert.That(new FileInfo(path).Length).IsEqualTo(length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task PreservesPartialFooterBeforeTruncatingAndRejectsOversizedRecords()
    {
        string path = NewPath();
        string? tail = null;
        try
        {
            using (var journal = Factory.Create(path, "identity"u8))
            {
                await Assert
                    .That(() => journal.Append(new byte[65537]))
                    .Throws<ArgumentOutOfRangeException>();
                journal.Append("first"u8);
                journal.Commit();
                journal.Append("second"u8);
                journal.Commit();
            }
            byte[] original = File.ReadAllBytes(path);
            int firstEnd = 40 + 56 + 4 + 5 + 72;
            File.WriteAllBytes(path, original.AsSpan(0, original.Length - 1).ToArray());
            using var resumed = Factory.Resume(path, "identity"u8);
            tail = resumed.PreservedTailPath;
            await Assert.That(resumed.Count).IsEqualTo(1L);
            await Assert.That(new FileInfo(path).Length).IsEqualTo((long)firstEnd);
            await Assert
                .That(
                    File.ReadAllBytes(tail!)
                        .SequenceEqual(
                            original.AsSpan(firstEnd, original.Length - firstEnd - 1).ToArray()
                        )
                )
                .IsTrue();
        }
        finally
        {
            File.Delete(path);
            if (tail is not null)
                File.Delete(tail);
        }
    }

    [Test]
    public async Task RejectsRecordLengthEvenWhenOuterChunkHashIsRecomputed()
    {
        string path = NewPath();
        try
        {
            using (var journal = Factory.Create(path, "identity"u8))
            {
                journal.Append("first"u8);
                journal.Commit();
            }
            byte[] bytes = File.ReadAllBytes(path);
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(40 + 20));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40 + 56), 65537);
            byte[] digest = System.Security.Cryptography.SHA256.HashData(
                bytes.AsSpan(40, 56 + length)
            );
            digest.CopyTo(bytes, 40 + 56 + length);
            digest.CopyTo(bytes, bytes.Length - 32);
            File.WriteAllBytes(path, bytes);
            await Assert
                .That(() => Factory.Resume(path, "identity"u8))
                .Throws<InvalidDataException>();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
