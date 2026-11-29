using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace SchaleImRunner.Storage;

internal enum JournalWriteStage
{
    BeforePayloadWrite,
    AfterPayloadWrite,
    BeforePayloadFlush,
    AfterPayloadFlush,
    BeforeFooterWrite,
    AfterFooterWrite,
    BeforeFooterFlush,
    AfterFooterFlush,
    BeforeReadback,
    AfterReadback,
    BeforePublish,
    AfterPublish,
}

public sealed class JournalCommitReceipt
{
    private readonly byte[] hash;
    public long Sequence { get; }
    public long RecordCount { get; }
    public ReadOnlySpan<byte> Hash => hash;

    internal JournalCommitReceipt(long sequence, long count, byte[] hash) =>
        (Sequence, RecordCount, this.hash) = (sequence, count, hash);
}

public sealed class EventJournal : IDisposable
{
    private const int HeaderSize = 40,
        ChunkHeaderSize = 56,
        MaxPayload = 4 * 1024 * 1024,
        MaxRecord = 64 * 1024;
    private readonly string path;
    private readonly byte[] identityHash;
    private readonly FileStream file;
    private readonly ILogger<EventJournal> logger;
    private readonly TimeProvider clock;
    private readonly Action<JournalWriteStage>? fault;
    private readonly MemoryStream pending = new();
    private int pendingCount;
    private long sequence,
        committedEnd = HeaderSize;
    private byte[] previous = new byte[32];
    private bool faulted;
    public long Count { get; private set; }
    public ReadOnlySpan<byte> LastHash => previous;
    public string? PreservedTailPath { get; private set; }

    internal EventJournal(
        string path,
        ReadOnlySpan<byte> identity,
        bool resume,
        ILogger<EventJournal> logger,
        TimeProvider clock,
        Action<JournalWriteStage>? fault
    )
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(clock);
        this.path = path;
        identityHash = SHA256.HashData(identity);
        this.logger = logger;
        this.clock = clock;
        this.fault = fault;
        long started = clock.GetTimestamp();
        file = new(
            path,
            resume ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read
        );
        try
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            "EVTJNL01"u8.CopyTo(header);
            identityHash.CopyTo(header[8..]);
            if (!resume)
            {
                file.Write(header);
                file.Flush(true);
                file.Position = 0;
            }
            Span<byte> actual = stackalloc byte[HeaderSize];
            file.ReadExactly(actual);
            if (!actual.SequenceEqual(header))
                throw new InvalidDataException("Journal identity or format differs.");
            if (resume)
                Recover();
            double elapsedMilliseconds = clock.GetElapsedTime(started).TotalMilliseconds;
            logger.ZLogInformation(
                $"Journal opened: resume={resume}, sequence={sequence - 1}, count={Count}, elapsedMilliseconds={elapsedMilliseconds}"
            );
        }
        catch (Exception exception)
        {
            file.Dispose();
            logger.ZLogError(exception, $"Journal initialization failed.");
            throw;
        }
    }

    public void Append(ReadOnlySpan<byte> record)
    {
        EnsureHealthy();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(record.Length, nameof(record));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(record.Length, MaxRecord, nameof(record));
        if (pending.Length + 4 + record.Length > MaxPayload)
            Commit();
        try
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, record.Length);
            pending.Write(length);
            pending.Write(record);
            pendingCount++;
            if (pendingCount == 1024 || pending.Length == MaxPayload)
                Commit();
        }
        catch (Exception exception)
        {
            faulted = true;
            logger.ZLogError(exception, $"Journal append failed.");
            throw;
        }
    }

    public JournalCommitReceipt Commit()
    {
        EnsureHealthy();
        if (pendingCount == 0)
            return new(sequence - 1, Count, previous);
        try
        {
            long started = clock.GetTimestamp(),
                start = file.Position;
            ReadOnlySpan<byte> payload = pending
                .GetBuffer()
                .AsSpan(0, checked((int)pending.Length));
            Span<byte> header = stackalloc byte[ChunkHeaderSize];
            "EVTCH001"u8.CopyTo(header);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], sequence);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..], pendingCount);
            BinaryPrimitives.WriteInt32LittleEndian(header[20..], payload.Length);
            previous.CopyTo(header[24..]);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(header);
            hash.AppendData(payload);
            byte[] digest = hash.GetHashAndReset();
            fault?.Invoke(JournalWriteStage.BeforePayloadWrite);
            file.Write(header);
            file.Write(payload);
            file.Write(digest);
            fault?.Invoke(JournalWriteStage.AfterPayloadWrite);
            fault?.Invoke(JournalWriteStage.BeforePayloadFlush);
            file.Flush(true);
            fault?.Invoke(JournalWriteStage.AfterPayloadFlush);
            fault?.Invoke(JournalWriteStage.BeforeFooterWrite);
            file.Write("EVTCOM01"u8);
            file.Write(digest);
            fault?.Invoke(JournalWriteStage.AfterFooterWrite);
            fault?.Invoke(JournalWriteStage.BeforeFooterFlush);
            file.Flush(true);
            fault?.Invoke(JournalWriteStage.AfterFooterFlush);
            fault?.Invoke(JournalWriteStage.BeforeReadback);
            file.Position = start;
            byte[] buffer = pending.GetBuffer();
            var verified = ReadChunk(file, sequence, previous, ref buffer);
            fault?.Invoke(JournalWriteStage.AfterReadback);
            fault?.Invoke(JournalWriteStage.BeforePublish);
            Count = checked(Count + verified.Count);
            sequence++;
            previous = verified.Hash;
            committedEnd = file.Position;
            pending.SetLength(0);
            pendingCount = 0;
            fault?.Invoke(JournalWriteStage.AfterPublish);
            double elapsedMilliseconds = clock.GetElapsedTime(started).TotalMilliseconds;
            logger.ZLogInformation(
                $"Journal committed: sequence={sequence - 1}, count={Count}, elapsedMilliseconds={elapsedMilliseconds}"
            );
            return new(sequence - 1, Count, previous);
        }
        catch (Exception exception)
        {
            faulted = true;
            logger.ZLogError(exception, $"Journal commit failed.");
            throw;
        }
    }

    private void Recover()
    {
        byte[] buffer = [];
        while (file.Position < file.Length)
        {
            long start = file.Position;
            if (!HasCompleteChunk(start) && !HasCommitAfter(start))
            {
                PreservedTailPath = path + ".tail-" + Guid.NewGuid().ToString("N");
                using (
                    var tail = new FileStream(
                        PreservedTailPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None
                    )
                )
                {
                    file.CopyTo(tail);
                    tail.Flush(true);
                }
                file.SetLength(start);
                file.Flush(true);
                file.Position = start;
                logger.ZLogWarning(
                    $"Journal preserved an uncommitted tail: sequence={sequence}, count={Count}"
                );
                return;
            }
            var chunk = ReadChunk(file, sequence, previous, ref buffer);
            Count = checked(Count + chunk.Count);
            previous = chunk.Hash;
            sequence++;
            committedEnd = file.Position;
        }
    }

    private bool HasCompleteChunk(long start)
    {
        if (file.Length - start < ChunkHeaderSize)
            return false;
        Span<byte> header = stackalloc byte[ChunkHeaderSize];
        file.ReadExactly(header);
        file.Position = start;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        return length >= 5
            && length <= MaxPayload
            && file.Length - start >= ChunkHeaderSize + (long)length + 72;
    }

    private bool HasCommitAfter(long start)
    {
        int matched = 0;
        while (file.Position < file.Length)
        {
            int value = file.ReadByte();
            matched =
                value == "EVTCOM01"u8[matched] ? matched + 1
                : value == 0x45 ? 1
                : 0;
            if (matched == 8 && file.Length - file.Position >= 32)
            {
                file.Position = start;
                return true;
            }
            if (matched == 8)
                matched = 0;
        }
        file.Position = start;
        return false;
    }

    private static (ReadOnlyMemory<byte> Payload, byte[] Hash, int Count) ReadChunk(
        FileStream source,
        long expectedSequence,
        ReadOnlySpan<byte> previous,
        ref byte[] buffer
    )
    {
        Span<byte> header = stackalloc byte[ChunkHeaderSize];
        source.ReadExactly(header);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header[16..]),
            length = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        if (
            !header[..8].SequenceEqual("EVTCH001"u8)
            || BinaryPrimitives.ReadInt64LittleEndian(header[8..]) != expectedSequence
            || count is < 1 or > 1024
            || length < count * 5
            || length > MaxPayload
            || !header[24..].SequenceEqual(previous)
        )
            throw new InvalidDataException("Corrupt journal chunk header.");
        if (buffer.Length < length)
            buffer = GC.AllocateUninitializedArray<byte>(
                Math.Max(length, Math.Min(MaxPayload, buffer.Length * 2))
            );
        Span<byte> payload = buffer.AsSpan(0, length);
        source.ReadExactly(payload);
        byte[] digest = new byte[32];
        source.ReadExactly(digest);
        Span<byte> footer = stackalloc byte[40];
        source.ReadExactly(footer);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        hash.AppendData(payload);
        if (
            !digest.AsSpan().SequenceEqual(hash.GetHashAndReset())
            || !footer[..8].SequenceEqual("EVTCOM01"u8)
            || !footer[8..].SequenceEqual(digest)
        )
            throw new InvalidDataException("Corrupt committed journal chunk.");
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            if (offset > length - 4)
                throw new InvalidDataException("Truncated journal record length.");
            int size = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]);
            offset += 4;
            if (size is < 1 or > MaxRecord || size > length - offset)
                throw new InvalidDataException("Invalid journal record length.");
            offset += size;
        }
        if (offset != length)
            throw new InvalidDataException("Trailing journal payload.");
        return (buffer.AsMemory(0, length), digest, count);
    }

    public IEnumerable<byte[]> ReadCommitted()
    {
        foreach (ReadOnlyMemory<byte> record in ReadCommittedMemory())
            yield return record.ToArray();
    }

    // Borrowed record bytes are valid only until the enumerator advances.
    internal IEnumerable<ReadOnlyMemory<byte>> ReadCommittedMemory(
        (long Count, byte[] Hash)? requiredCommit = null
    )
    {
        EnsureHealthy();
        long end = committedEnd,
            index = 0;
        byte[] prior = new byte[32];
        long count = 0;
        bool found = requiredCommit is null;
        byte[] buffer = [];
        using var source = OpenReader();
        if (requiredCommit is { Count: 0 } empty)
            found = prior.AsSpan().SequenceEqual(empty.Hash);
        while (source.Position < end)
        {
            var chunk = ReadVerified(source, index++, prior, ref buffer);
            prior = chunk.Hash;
            count += chunk.Count;
            if (!found && requiredCommit is { } required && count >= required.Count)
            {
                if (count != required.Count || !prior.AsSpan().SequenceEqual(required.Hash))
                    throw new InvalidDataException(
                        "Saved results refer to a different journal commit."
                    );
                found = true;
            }
            if (source.Position > end)
                throw new InvalidDataException("Journal changed across committed boundary.");
            int offset = 0;
            for (int i = 0; i < chunk.Count; i++)
            {
                int size = BinaryPrimitives.ReadInt32LittleEndian(chunk.Payload.Span[offset..]);
                offset += 4;
                ReadOnlyMemory<byte> record = chunk.Payload.Slice(offset, size);
                offset += size;
                yield return record;
            }
        }
        if (!found)
            throw new InvalidDataException("Saved results refer to a missing journal commit.");
    }

    private FileStream OpenReader()
    {
        FileStream? source = null;
        try
        {
            source = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[HeaderSize];
            source.ReadExactly(header);
            if (
                !header[..8].SequenceEqual("EVTJNL01"u8) || !header[8..].SequenceEqual(identityHash)
            )
                throw new InvalidDataException("Journal identity or format differs.");
            return source;
        }
        catch (Exception exception)
        {
            faulted = true;
            source?.Dispose();
            logger.ZLogError(exception, $"Journal reader initialization failed.");
            throw;
        }
    }

    private (ReadOnlyMemory<byte> Payload, byte[] Hash, int Count) ReadVerified(
        FileStream source,
        long index,
        byte[] prior,
        ref byte[] buffer
    )
    {
        EnsureHealthy();
        try
        {
            return ReadChunk(source, index, prior, ref buffer);
        }
        catch (Exception exception)
        {
            faulted = true;
            logger.ZLogError(exception, $"Journal read failed.");
            throw;
        }
    }

    private void EnsureHealthy()
    {
        ObjectDisposedException.ThrowIf(!file.CanWrite, this);
        if (faulted)
            ThrowHelper.ThrowIfInvalidOperation("Journal writer is faulted.");
    }

    public void Dispose()
    {
        pending.Dispose();
        file.Dispose();
    }
}
