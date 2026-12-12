using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using ZLogger;

namespace SchaleImRunner.Storage;

internal enum BoardWriteStage
{
    BeforeHeaderWrite,
    AfterHeaderWrite,
    BeforeHeaderFlush,
    AfterHeaderFlush,
    BeforeHeaderReadback,
    AfterHeaderReadback,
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

// The strategy loop visits the same immutable board consecutively, including in reverse order.
internal sealed class PlannedBoardReader(BoardStore store, int boardsPerPreset)
{
    private StoredBoard? previous;

    public StoredBoard Read(GameKey key)
    {
        if (
            previous is null
            || previous.PresetIndex != key.PresetIndex
            || previous.Ordinal != key.Ordinal
        )
            previous = store.Read(checked(key.PresetIndex * boardsPerPreset + key.Ordinal));
        return previous;
    }
}

public sealed class StoredBoard
{
    private readonly ImmutableArray<Placement> placements;
    private readonly byte[] contentHash;
    public ReadOnlySpan<byte> ContentHash => contentHash;
    public int CommitSequence { get; }
    public int PresetIndex { get; }
    public int Ordinal { get; }
    public UInt128 Rank { get; }
    public ImmutableArray<Placement> Placements => placements;

    internal StoredBoard(
        int preset,
        int ordinal,
        UInt128 rank,
        Placement[] placements,
        byte[] contentHash,
        int sequence
    ) =>
        (PresetIndex, Ordinal, Rank, this.placements, this.contentHash, CommitSequence) = (
            preset,
            ordinal,
            rank,
            ImmutableCollectionsMarshal.AsImmutableArray(placements),
            contentHash,
            sequence
        );
}

public sealed class BoardCommitReceipt
{
    private readonly byte[] hash;
    public int BoardCount { get; }
    public int Sequence { get; }
    public ReadOnlySpan<byte> Hash => hash;

    internal BoardCommitReceipt(int count, byte[] hash, int sequence) =>
        (BoardCount, this.hash, Sequence) = (count, hash, sequence);
}

public sealed class BoardStore : IDisposable
{
    private const int MaxPayload = 4 * 1024 * 1024;
    private readonly FileStream file = null!;
    private readonly ILogger<BoardStore> logger;
    private readonly TimeProvider timeProvider;
    private readonly Action<BoardWriteStage>? fault;
    private readonly BoardPlan plan;
    private readonly ImmutableArray<CompiledSampler> samplers;
    private readonly List<(long Offset, int Sequence)> records = [];
    private readonly MemoryStream pending = new();
    private byte[] previous = new byte[32];
    private int pendingCount;
    private int sequence;
    private bool faulted;
    public int Count => records.Count;
    public string? PreservedTailPath { get; private set; }

    internal static BoardStore Create(
        string path,
        BoardPlan plan,
        ImmutableArray<CompiledSampler> samplers,
        ILogger<BoardStore> logger,
        TimeProvider timeProvider,
        Action<BoardWriteStage>? fault = null
    ) => new(path, plan, samplers, false, logger, timeProvider, fault);

    internal static BoardStore Resume(
        string path,
        BoardPlan plan,
        ImmutableArray<CompiledSampler> samplers,
        ILogger<BoardStore> logger,
        TimeProvider timeProvider,
        Action<BoardWriteStage>? fault = null
    ) => new(path, plan, samplers, true, logger, timeProvider, fault);

    private BoardStore(
        string path,
        BoardPlan plan,
        ImmutableArray<CompiledSampler> samplers,
        bool resume,
        ILogger<BoardStore> logger,
        TimeProvider timeProvider,
        Action<BoardWriteStage>? fault
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.logger = logger;
        this.timeProvider = timeProvider;
        this.fault = fault;
        long started = timeProvider.GetTimestamp();
        _ = checked(plan.BoardsPerPreset * plan.Presets.Length);
        this.plan = plan;
        this.samplers = samplers;
        if (samplers.IsDefaultOrEmpty || samplers.Length != plan.Presets.Length)
            throw new ArgumentException("Sampler count differs from plan.");
        for (int i = 0; i < samplers.Length; i++)
            if (
                samplers[i].Available != Cells.All
                || !samplers[i].Preset.ValueEquals(plan.Presets[i])
            )
                throw new ArgumentException("Sampler preset differs from plan.");
        try
        {
            file = new FileStream(
                path,
                resume ? FileMode.Open : FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.Read
            );
            byte[] header = Header();
            if (!resume)
            {
                fault?.Invoke(BoardWriteStage.BeforeHeaderWrite);
                file.Write(header);
                fault?.Invoke(BoardWriteStage.AfterHeaderWrite);
                fault?.Invoke(BoardWriteStage.BeforeHeaderFlush);
                file.Flush(true);
                fault?.Invoke(BoardWriteStage.AfterHeaderFlush);
                fault?.Invoke(BoardWriteStage.BeforeHeaderReadback);
                file.Position = 0;
                byte[] actual = new byte[header.Length];
                file.ReadExactly(actual);
                if (!actual.AsSpan().SequenceEqual(header))
                    throw new InvalidDataException("Board header readback failed.");
                fault?.Invoke(BoardWriteStage.AfterHeaderReadback);
            }
            else
            {
                byte[] actual = new byte[header.Length];
                file.ReadExactly(actual);
                if (!actual.AsSpan().SequenceEqual(header))
                    throw new InvalidDataException("Board store plan or versions differ.");
                Recover(path);
            }
            double elapsedMilliseconds = timeProvider.GetElapsedTime(started).TotalMilliseconds;
            if (resume)
                logger.ZLogInformation(
                    $"Board store resumed: sequence={sequence - 1}, count={Count}, elapsedMilliseconds={elapsedMilliseconds}"
                );
            else
                logger.ZLogInformation(
                    $"Board store created: sequence={sequence - 1}, count={Count}, elapsedMilliseconds={elapsedMilliseconds}"
                );
        }
        catch (Exception exception)
        {
            file?.Dispose();
            logger.ZLogError(exception, $"Board store initialization failed.");
            throw;
        }
    }

    private byte[] Header()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("boards/v1"u8);
        WriteBytes(writer, plan.SemanticId);
        WriteBytes(writer, OrdinalRandom.Version);
        WriteBytes(writer, CompiledSampler.Version);
        writer.Write(plan.RootSeed);
        writer.Write(plan.BoardsPerPreset);
        writer.Write(plan.Presets.Length);
        foreach (var preset in plan.Presets)
        {
            WriteBytes(writer, preset.Id);
            foreach (var kind in preset.Kinds)
            {
                writer.Write(kind.Height);
                writer.Write(kind.Width);
                writer.Write(kind.Count);
            }
        }
        ReadOnlySpan<byte> definition = buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
        writer.Write(SHA256.HashData(definition));
        return buffer.ToArray();
    }

    private static void WriteBytes(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    public void Append(
        int presetIndex,
        int ordinal,
        UInt128 rank,
        ReadOnlySpan<Placement> placements
    )
    {
        EnsureHealthy();
        int index = checked(Count + pendingCount);
        if (
            presetIndex != index / plan.BoardsPerPreset
            || ordinal != index % plan.BoardsPerPreset
            || presetIndex >= plan.Presets.Length
        )
            throw new ArgumentException(
                "Boards must follow the exact planned preset/ordinal order."
            );
        if (placements.Length > Cells.Count)
            throw new ArgumentException("Too many board placements.", nameof(placements));
        Span<Placement> sorted = stackalloc Placement[placements.Length];
        placements.CopyTo(sorted);
        sorted.Sort(
            (a, b) => a.Kind != b.Kind ? a.Kind.CompareTo(b.Kind) : a.Mask.CompareTo(b.Mask)
        );
        Validate(presetIndex, rank, sorted);
        if (rank != plan.DrawRank(presetIndex, ordinal, samplers[presetIndex].Total))
            throw new InvalidDataException("Board rank differs from the ordinal stream.");
        Span<byte> content = stackalloc byte[28 + sorted.Length * 12];
        BinaryPrimitives.WriteInt32LittleEndian(content, presetIndex);
        BinaryPrimitives.WriteInt32LittleEndian(content[4..], ordinal);
        BinaryPrimitives.WriteUInt64LittleEndian(content[8..], (ulong)rank);
        BinaryPrimitives.WriteUInt64LittleEndian(content[16..], (ulong)(rank >> 64));
        BinaryPrimitives.WriteInt32LittleEndian(content[24..], sorted.Length);
        for (int i = 0; i < sorted.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(content[(28 + i * 12)..], sorted[i].Kind);
            BinaryPrimitives.WriteUInt64LittleEndian(content[(32 + i * 12)..], sorted[i].Mask);
        }
        try
        {
            Span<byte> length = stackalloc byte[4],
                digest = stackalloc byte[32];
            BinaryPrimitives.WriteInt32LittleEndian(length, content.Length);
            SHA256.HashData(content, digest);
            pending.Write(length);
            pending.Write(content);
            pending.Write(digest);
            pendingCount++;
            if (pendingCount == 128 || pending.Length >= MaxPayload)
                Commit();
        }
        catch (Exception exception)
        {
            faulted = true;
            logger.ZLogError(exception, $"Board store append failed.");
            throw;
        }
    }

    private void Validate(int preset, UInt128 rank, ReadOnlySpan<Placement> placements)
    {
        if (rank >= samplers[preset].Total || samplers[preset].Rank(placements) != rank)
            throw new InvalidDataException("Board does not match its exact rank.");
        Span<int> counts = stackalloc int[3];
        counts.Clear();
        ulong occupied = 0;
        Placement prior = new(-1, 0);
        foreach (var p in placements)
        {
            plan.Presets[preset].Validate(p);
            if (
                (occupied & p.Mask) != 0
                || p.Kind < prior.Kind
                || (p.Kind == prior.Kind && p.Mask <= prior.Mask)
            )
                throw new InvalidDataException("Invalid placement order or overlap.");
            occupied |= p.Mask;
            counts[p.Kind]++;
            prior = p;
        }
        for (int k = 0; k < 3; k++)
            if (counts[k] != plan.Presets[preset].Kinds[k].Count)
                throw new InvalidDataException("Incorrect item counts.");
    }

    public BoardCommitReceipt Commit()
    {
        EnsureHealthy();
        if (pendingCount == 0)
            return new(Count, previous, sequence - 1);
        try
        {
            long started = timeProvider.GetTimestamp();
            long start = file.Position;
            ReadOnlySpan<byte> payload = pending
                .GetBuffer()
                .AsSpan(0, checked((int)pending.Length));
            Span<byte> header = stackalloc byte[52];
            "BRDCH001"u8.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header[8..], payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header[12..], pendingCount);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..], sequence);
            previous.CopyTo(header[20..]);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(header);
            hash.AppendData(payload);
            byte[] digest = hash.GetHashAndReset();
            fault?.Invoke(BoardWriteStage.BeforePayloadWrite);
            file.Write(header);
            file.Write(payload);
            file.Write(digest);
            fault?.Invoke(BoardWriteStage.AfterPayloadWrite);
            fault?.Invoke(BoardWriteStage.BeforePayloadFlush);
            file.Flush(true);
            fault?.Invoke(BoardWriteStage.AfterPayloadFlush);
            fault?.Invoke(BoardWriteStage.BeforeFooterWrite);
            file.Write("BRDCOM01"u8);
            file.Write(digest);
            fault?.Invoke(BoardWriteStage.AfterFooterWrite);
            fault?.Invoke(BoardWriteStage.BeforeFooterFlush);
            file.Flush(true);
            fault?.Invoke(BoardWriteStage.AfterFooterFlush);
            fault?.Invoke(BoardWriteStage.BeforeReadback);
            file.Position = start;
            byte[] buffer = pending.GetBuffer();
            var verified = ReadChunk(ref buffer);
            fault?.Invoke(BoardWriteStage.AfterReadback);
            fault?.Invoke(BoardWriteStage.BeforePublish);
            PublishChunk(verified);
            pending.SetLength(0);
            pendingCount = 0;
            fault?.Invoke(BoardWriteStage.AfterPublish);
            double elapsedMilliseconds = timeProvider.GetElapsedTime(started).TotalMilliseconds;
            logger.ZLogInformation(
                $"Board store committed: sequence={sequence - 1}, count={Count}, elapsedMilliseconds={elapsedMilliseconds}"
            );
            return new(Count, previous, sequence - 1);
        }
        catch (Exception exception)
        {
            faulted = true;
            logger.ZLogError(exception, $"Board store commit failed.");
            throw;
        }
    }

    private void Recover(string path)
    {
        byte[] buffer = [];
        while (file.Position < file.Length)
        {
            long start = file.Position;
            if (!HasCompleteChunk(start) && !HasCommitAfter(start))
            {
                PreservedTailPath = path + ".tail-" + Guid.NewGuid().ToString("N");
                file.Position = start;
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
                    $"Board store preserved an uncommitted tail: sequence={sequence}, count={Count}"
                );
                return;
            }
            PublishChunk(ReadChunk(ref buffer));
        }
    }

    private bool HasCompleteChunk(long start)
    {
        if (file.Length - start < 52)
            return false;
        Span<byte> header = stackalloc byte[52];
        file.ReadExactly(header);
        file.Position = start;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        return length >= 28 && length <= MaxPayload && file.Length - start >= 52L + length + 72;
    }

    private bool HasCommitAfter(long start)
    {
        file.Position = start;
        int matched = 0;
        while (file.Position < file.Length)
        {
            int value = file.ReadByte();
            matched =
                value == "BRDCOM01"u8[matched] ? matched + 1
                : value == 0x42 ? 1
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

    private (List<(long Offset, int Sequence)> Offsets, byte[] Hash) ReadChunk(ref byte[] buffer)
    {
        Span<byte> header = stackalloc byte[52];
        file.ReadExactly(header);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        if (
            !header[..8].SequenceEqual("BRDCH001"u8)
            || length < 28
            || length > MaxPayload
            || count < 1
            || count > 128
            || BinaryPrimitives.ReadInt32LittleEndian(header[16..]) != sequence
            || !header[20..].SequenceEqual(previous)
        )
            throw new InvalidDataException("Corrupt board chunk header.");
        long payloadStart = file.Position;
        if (buffer.Length < length)
            buffer = GC.AllocateUninitializedArray<byte>(
                Math.Max(length, Math.Min(MaxPayload, buffer.Length * 2))
            );
        Span<byte> payload = buffer.AsSpan(0, length);
        file.ReadExactly(payload);
        byte[] digest = new byte[32];
        file.ReadExactly(digest);
        Span<byte> footer = stackalloc byte[40],
            expected = stackalloc byte[32];
        file.ReadExactly(footer);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        hash.AppendData(payload);
        hash.GetHashAndReset(expected);
        if (
            !digest.AsSpan().SequenceEqual(expected)
            || !footer[..8].SequenceEqual("BRDCOM01"u8)
            || !footer[8..].SequenceEqual(digest)
        )
            throw new InvalidDataException("Corrupt committed board chunk.");
        var offsets = new List<(long Offset, int Sequence)>(count);
        Span<Placement> placements = stackalloc Placement[Cells.Count];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            offsets.Add((payloadStart + offset, sequence));
            if (offset > payload.Length - 4)
                throw new InvalidDataException("Truncated board record length.");
            int recordLength = ReadRecordLength(payload[offset..]);
            offset += 4;
            if (recordLength + 32 > payload.Length - offset)
                throw new InvalidDataException("Truncated board record.");
            var (PresetIndex, Ordinal, Rank, PlacementCount) = DecodeBoard(
                payload.Slice(offset, recordLength),
                payload.Slice(offset + recordLength, 32),
                placements
            );
            offset += recordLength + 32;
            int index = checked(Count + i);
            if (
                PresetIndex != index / plan.BoardsPerPreset
                || Ordinal != index % plan.BoardsPerPreset
                || PresetIndex >= plan.Presets.Length
            )
                throw new InvalidDataException("Board sequence differs from plan.");
            Validate(PresetIndex, Rank, placements[..PlacementCount]);
            if (Rank != plan.DrawRank(PresetIndex, Ordinal, samplers[PresetIndex].Total))
                throw new InvalidDataException("Board rank differs from the ordinal stream.");
        }
        if (offset != payload.Length)
            throw new InvalidDataException("Trailing board payload.");
        return (offsets, digest);
    }

    private void PublishChunk((List<(long Offset, int Sequence)> Offsets, byte[] Hash) chunk)
    {
        records.AddRange(chunk.Offsets);
        previous = chunk.Hash;
        sequence++;
    }

    private static int ReadRecordLength(ReadOnlySpan<byte> bytes)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (length < 28 || length > 28 + Cells.Count * 12 || (length - 28) % 12 != 0)
            throw new InvalidDataException("Invalid board record length.");
        return length;
    }

    private static StoredBoard ReadBoard(FileStream source, int sequence)
    {
        Span<byte> prefix = stackalloc byte[4];
        source.ReadExactly(prefix);
        int length = ReadRecordLength(prefix);
        Span<byte> content = stackalloc byte[length];
        source.ReadExactly(content);
        byte[] digest = new byte[32];
        source.ReadExactly(digest);
        Span<Placement> placements = stackalloc Placement[Cells.Count];
        var (PresetIndex, Ordinal, Rank, PlacementCount) = DecodeBoard(content, digest, placements);
        return new(
            PresetIndex,
            Ordinal,
            Rank,
            placements[..PlacementCount].ToArray(),
            digest,
            sequence
        );
    }

    private static (int PresetIndex, int Ordinal, UInt128 Rank, int PlacementCount) DecodeBoard(
        ReadOnlySpan<byte> content,
        ReadOnlySpan<byte> digest,
        Span<Placement> placements
    )
    {
        Span<byte> expected = stackalloc byte[32];
        SHA256.HashData(content, expected);
        if (!digest.SequenceEqual(expected))
            throw new InvalidDataException("Corrupt board record hash.");
        int preset = BinaryPrimitives.ReadInt32LittleEndian(content);
        int ordinal = BinaryPrimitives.ReadInt32LittleEndian(content[4..]);
        UInt128 rank =
            BinaryPrimitives.ReadUInt64LittleEndian(content[8..])
            | ((UInt128)BinaryPrimitives.ReadUInt64LittleEndian(content[16..]) << 64);
        int count = BinaryPrimitives.ReadInt32LittleEndian(content[24..]);
        if (count != (content.Length - 28) / 12)
            throw new InvalidDataException("Invalid placement count or length.");
        for (int i = 0; i < count; i++)
            placements[i] = new(
                BinaryPrimitives.ReadInt32LittleEndian(content[(28 + i * 12)..]),
                BinaryPrimitives.ReadUInt64LittleEndian(content[(32 + i * 12)..])
            );
        return (preset, ordinal, rank, count);
    }

    public StoredBoard Read(int index)
    {
        EnsureHealthy();
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, records.Count);
        try
        {
            long end = file.Position;
            try
            {
                var (Offset, Sequence) = records[index];
                file.Position = Offset;
                var board = ReadBoard(file, Sequence);
                if (
                    board.PresetIndex != index / plan.BoardsPerPreset
                    || board.Ordinal != index % plan.BoardsPerPreset
                )
                    throw new InvalidDataException("Board sequence differs from plan.");
                return board;
            }
            finally
            {
                file.Position = end;
            }
        }
        catch (Exception exception)
        {
            faulted = true;
            logger.ZLogError(exception, $"Board store read failed.");
            throw;
        }
    }

    private void EnsureHealthy()
    {
        ObjectDisposedException.ThrowIf(!file.CanWrite, this);
        if (faulted)
            ThrowHelper.ThrowIfInvalidOperation("Board writer is faulted.");
    }

    public void Dispose()
    {
        pending.Dispose();
        file.Dispose();
    }
}
