using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Execution;

public readonly record struct GameKey(int PresetIndex, int Ordinal, StrategyId Strategy);

public enum RunEventKind : byte
{
    GameStarted = 0,
    CellOpened = 1,
    GameTerminal = 2,
    GameFailure = 3,
    SegmentStopped = 4,
    GameResumed = 5,
}

public enum RunStatus : byte
{
    Succeeded = 0,
    Failed = 1,
    Incomplete = 2,
}

public enum RunStopReason : byte
{
    None = 0,
    Cancelled = 1,
    Deadline = 2,
    ResourceLimit = 3,
    Interrupted = 4,
    NumericInvariant = 5,
    InvariantViolation = 6,
    Storage = 7,
    CorruptJournal = 8,
    DeviceFailure = 9,
}

public sealed class RunEvent
{
    private readonly byte[] stateHash,
        memoryHash;
    private readonly int[] draftOrder;

    internal RunEvent(
        RunEventKind kind,
        Guid segment,
        GameKey key,
        int generation,
        int cell,
        ulong g,
        Placement? revealed,
        byte[] stateHash,
        byte[] memoryHash,
        int calls,
        int misses,
        RunStopReason reason,
        RunStatus status,
        bool recovery,
        int[] draftOrder,
        int draftCursor
    ) =>
        (
            Kind,
            Segment,
            Key,
            Generation,
            Cell,
            G,
            Revealed,
            this.stateHash,
            this.memoryHash,
            Calls,
            Misses,
            Reason,
            Status,
            IsRecovery,
            this.draftOrder,
            DraftCursor
        ) = (
            kind,
            segment,
            key,
            generation,
            cell,
            g,
            revealed,
            stateHash,
            memoryHash,
            calls,
            misses,
            reason,
            status,
            recovery,
            draftOrder,
            draftCursor
        );

    public RunEventKind Kind { get; }
    public Guid Segment { get; }
    public GameKey Key { get; }
    public int Generation { get; }
    public int Cell { get; }
    public ulong G { get; }
    public Placement? Revealed { get; }
    public ReadOnlySpan<byte> StateHash => stateHash;
    public ReadOnlySpan<byte> MemoryHash => memoryHash;
    public int Calls { get; }
    public int Misses { get; }
    public RunStopReason Reason { get; }
    public RunStatus Status { get; }
    public bool IsRecovery { get; }
    public ReadOnlySpan<int> DraftOrder => draftOrder;
    public int DraftCursor { get; }
}

public static class RunEvents
{
    private const int FixedSize = 145;

    public static RunEvent Started(
        GameKey key,
        Guid segment,
        PublicState state,
        PolicyMemory memory
    ) => Snapshot(RunEventKind.GameStarted, key, segment, state, memory, RunStopReason.None);

    public static RunEvent Resumed(
        GameKey key,
        Guid segment,
        PublicState state,
        PolicyMemory memory
    ) => Snapshot(RunEventKind.GameResumed, key, segment, state, memory, RunStopReason.None);

    public static RunEvent Terminal(
        GameKey key,
        Guid segment,
        PublicState state,
        PolicyMemory memory
    ) =>
        state.IsComplete
            ? Snapshot(RunEventKind.GameTerminal, key, segment, state, memory, RunStopReason.None)
            : throw new ArgumentException(
                "A terminal event requires a completed game.",
                nameof(state)
            );

    public static RunEvent Failure(
        GameKey key,
        Guid segment,
        PublicState state,
        PolicyMemory memory,
        RunStopReason reason
    ) => Snapshot(RunEventKind.GameFailure, key, segment, state, memory, reason);

    private static RunEvent Snapshot(
        RunEventKind kind,
        GameKey key,
        Guid segment,
        PublicState state,
        PolicyMemory memory,
        RunStopReason reason
    )
    {
        if (
            key.Strategy != memory.Strategy
            || memory.Generation != state.Generation
            || memory.BoundState is not null && !memory.BoundState.ValueEquals(state)
        )
            throw new ArgumentException("Event state and policy memory differ.");
        byte[] stateHash = HashState(state);
        var result = new RunEvent(
            kind,
            segment,
            key,
            state.Generation,
            -1,
            0,
            null,
            stateHash,
            HashMemoryWithState(memory, stateHash),
            state.Generation,
            state.EmptyOpens,
            reason,
            StatusFor(reason),
            false,
            [],
            0
        );
        Validate(result);
        return result;
    }

    public static RunEvent Opened(
        GameKey key,
        Guid segment,
        PolicyProposal proposal,
        Observation observation,
        PolicyMemory nextMemory
    )
    {
        if (
            key.Strategy != nextMemory.Strategy
            || proposal.Plan.Strategy != key.Strategy
            || nextMemory.Generation != observation.After.Generation
            || proposal.Cell != observation.Cell
            || !proposal.Plan.State.ValueEquals(observation.Before)
            || nextMemory.BoundState is null
            || !nextMemory.BoundState.ValueEquals(observation.After)
        )
            throw new ArgumentException("Event observation and policy proposal differ.");
        byte[] stateHash = HashState(observation.After);
        var result = new RunEvent(
            RunEventKind.CellOpened,
            segment,
            key,
            observation.After.Generation,
            observation.Cell,
            proposal.G,
            observation.Item,
            stateHash,
            HashMemoryWithState(nextMemory, stateHash),
            observation.After.Generation,
            observation.After.EmptyOpens,
            RunStopReason.None,
            RunStatus.Succeeded,
            observation.IsRecovery,
            proposal.Draft is L15PolicyMemory retained ? retained.OwnedOrder : [],
            proposal.Draft is L15PolicyMemory positioned ? positioned.Cursor : 0
        );
        Validate(result);
        return result;
    }

    public static RunEvent Stopped(Guid segment, RunStopReason reason)
    {
        var result = new RunEvent(
            RunEventKind.SegmentStopped,
            segment,
            new(-1, -1, StrategyId.G07),
            -1,
            -1,
            0,
            null,
            new byte[32],
            new byte[32],
            -1,
            -1,
            reason,
            StatusFor(reason),
            false,
            [],
            0
        );
        Validate(result);
        return result;
    }

    public static RunStatus StatusFor(RunStopReason reason) =>
        reason switch
        {
            RunStopReason.None => RunStatus.Succeeded,
            RunStopReason.Cancelled
            or RunStopReason.Deadline
            or RunStopReason.ResourceLimit
            or RunStopReason.Interrupted => RunStatus.Incomplete,
            RunStopReason.NumericInvariant
            or RunStopReason.InvariantViolation
            or RunStopReason.Storage
            or RunStopReason.CorruptJournal
            or RunStopReason.DeviceFailure => RunStatus.Failed,
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };

    // Only for events already validated by the factories above. Append copies the payload synchronously.
    internal static void AppendValidated(
        EventJournal journal,
        RunEvent value,
        Span<byte> trace = default
    )
    {
        Span<byte> buffer = stackalloc byte[32 + FixedSize + Cells.Count * 4];
        Span<byte> record = buffer.Slice(32, FixedSize + value.DraftOrder.Length * 4);
        Encode(value, logical: false, record);
        journal.Append(record);
        if (trace.IsEmpty)
            return;
        trace.CopyTo(buffer);
        // RUNEVT01 and four metadata bytes precede the segment GUID. Logical traces omit its identity.
        record.Slice(12, 16).Clear();
        SHA256.HashData(buffer[..(32 + record.Length)], trace);
    }

    public static byte[] Encode(RunEvent value) => Encode(value, logical: false);

    private static byte[] Encode(RunEvent value, bool logical)
    {
        Validate(value);
        var bytes = new byte[FixedSize + value.DraftOrder.Length * 4];
        Encode(value, logical, bytes);
        return bytes;
    }

    private static void Encode(RunEvent value, bool logical, Span<byte> bytes)
    {
        var writer = new Writer(bytes);
        writer.Bytes("RUNEVT01"u8);
        writer.Byte((byte)value.Kind);
        writer.Byte((byte)value.Reason);
        writer.Byte((byte)value.Status);
        writer.Byte(value.IsRecovery ? (byte)1 : (byte)0);
        writer.Guid(logical ? Guid.Empty : value.Segment);
        writer.Int(value.Key.PresetIndex);
        writer.Int(value.Key.Ordinal);
        writer.Byte((byte)value.Key.Strategy);
        writer.Int(value.Generation);
        writer.Int(value.Cell);
        writer.ULong(value.G);
        writer.Int(value.Revealed?.Kind ?? -1);
        writer.ULong(value.Revealed?.Mask ?? 0);
        writer.Int(value.Calls);
        writer.Int(value.Misses);
        writer.Bytes(value.StateHash);
        writer.Bytes(value.MemoryHash);
        writer.Int(value.DraftCursor);
        writer.Int(value.DraftOrder.Length);
        foreach (int cell in value.DraftOrder)
            writer.Int(cell);
    }

    public static RunEvent Decode(ReadOnlySpan<byte> bytes)
    {
        if (
            bytes.Length < FixedSize
            || bytes.Length > FixedSize + Cells.Count * 4
            || !bytes[..8].SequenceEqual("RUNEVT01"u8)
        )
            throw new InvalidDataException("Invalid run event format or length.");
        var reader = new Reader(bytes[8..]);
        var kind = (RunEventKind)reader.Byte();
        var reason = (RunStopReason)reader.Byte();
        var status = (RunStatus)reader.Byte();
        byte flags = reader.Byte();
        if (flags > 1)
            throw new InvalidDataException("Unknown run event flags.");
        Guid segment = reader.Guid();
        int preset = reader.Int(),
            ordinal = reader.Int();
        var strategy = (StrategyId)reader.Byte();
        int generation = reader.Int(),
            cell = reader.Int();
        ulong g = reader.ULong();
        int itemKind = reader.Int();
        ulong mask = reader.ULong();
        Placement? item = itemKind == -1 && mask == 0 ? null : new Placement(itemKind, mask);
        int calls = reader.Int(),
            misses = reader.Int();
        byte[] stateHash = reader.Bytes(32).ToArray(),
            memoryHash = reader.Bytes(32).ToArray();
        int cursor = reader.Int(),
            length = reader.Int();
        if (length is < 0 or > Cells.Count || bytes.Length != FixedSize + length * 4)
            throw new InvalidDataException("Invalid retained-order length.");
        var order = new int[length];
        for (int i = 0; i < length; i++)
            order[i] = reader.Int();
        var result = new RunEvent(
            kind,
            segment,
            new(preset, ordinal, strategy),
            generation,
            cell,
            g,
            item,
            stateHash,
            memoryHash,
            calls,
            misses,
            reason,
            status,
            flags != 0,
            order,
            cursor
        );
        Validate(result);
        return result;
    }

    private static void Validate(RunEvent value)
    {
        if (
            !Enum.IsDefined(value.Kind)
            || !Enum.IsDefined(value.Reason)
            || !Enum.IsDefined(value.Status)
            || !Enum.IsDefined(value.Key.Strategy)
            || value.Segment == Guid.Empty
            || value.StateHash.Length != 32
            || value.MemoryHash.Length != 32
            || value.Status != StatusFor(value.Reason)
        )
            ThrowInvalidMetadata();
        if (value.Kind == RunEventKind.SegmentStopped)
        {
            if (
                value.Key != new GameKey(-1, -1, StrategyId.G07)
                || value.Generation != -1
                || value.Calls != -1
                || value.Misses != -1
                || !AllZero(value.StateHash)
                || !AllZero(value.MemoryHash)
            )
                throw new InvalidDataException("Invalid segment stop metadata.");
        }
        else if (
            value.Key.PresetIndex < 0
            || value.Key.Ordinal < 0
            || value.Generation is < 0 or > Cells.Count
            || value.Calls != value.Generation
            || value.Misses < 0
            || value.Misses > value.Calls
        )
            throw new InvalidDataException("Invalid game event counters.");
        if (value.Kind == RunEventKind.CellOpened)
        {
            if (
                value.Cell is < 0 or >= Cells.Count
                || value.Generation == 0
                || (value.G & ~Cells.All) != 0
                || value.IsRecovery && value.G != 0
                || value.IsRecovery && value.Revealed is null
                || !value.IsRecovery && (value.G & (1UL << value.Cell)) == 0
            )
                throw new InvalidDataException("Invalid opening event.");
            if (
                value.Revealed is { } item
                && (
                    item.Kind is < 0 or > 2
                    || item.Mask == 0
                    || (item.Mask & ~Cells.All) != 0
                    || (item.Mask & (1UL << value.Cell)) == 0
                )
            )
                throw new InvalidDataException("Invalid revealed placement.");
            ulong seen = 0;
            foreach (int entry in value.DraftOrder)
            {
                if (entry is < 0 or >= Cells.Count || (seen & (1UL << entry)) != 0)
                    throw new InvalidDataException("Invalid retained order.");
                seen |= 1UL << entry;
            }
            if (
                value.DraftOrder.Length > Cells.Count
                || value.DraftCursor < 0
                || (
                    value.DraftOrder.IsEmpty
                        ? value.DraftCursor != 0
                        : value.DraftCursor >= value.DraftOrder.Length
                )
                || !value.DraftOrder.IsEmpty && value.Key.Strategy != StrategyId.L15
            )
                throw new InvalidDataException("Invalid retained-order cursor.");
        }
        else if (
            value.Cell != -1
            || value.G != 0
            || value.Revealed is not null
            || value.IsRecovery
            || !value.DraftOrder.IsEmpty
            || value.DraftCursor != 0
        )
            throw new InvalidDataException("Unexpected opening fields on a non-opening event.");
        if (value.Kind == RunEventKind.GameStarted && (value.Generation != 0 || value.Misses != 0))
            throw new InvalidDataException("A game must start at generation zero.");
        if (
            (
                value.Kind
                is RunEventKind.GameStarted
                    or RunEventKind.GameResumed
                    or RunEventKind.CellOpened
                    or RunEventKind.GameTerminal
            )
                && value.Reason != RunStopReason.None
            || value.Kind == RunEventKind.GameFailure && value.Reason == RunStopReason.None
        )
            throw new InvalidDataException("Invalid event stop reason.");
    }

    [DoesNotReturn]
    private static void ThrowInvalidMetadata() =>
        throw new InvalidDataException("Invalid run event metadata.");

    private static bool AllZero(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
            if (value != 0)
                return false;
        return true;
    }

    public static byte[] HashState(PublicState state)
    {
        var hash = new byte[SHA256.HashSizeInBytes];
        HashState(state, hash);
        return hash;
    }

    internal static void HashState(PublicState state, Span<byte> hash)
    {
        Span<byte> bytes = stackalloc byte[4 + 36 + 8 + 4 + Cells.Count * 12];
        var writer = new Writer(bytes);
        writer.Int(1);
        foreach (ItemKind kind in state.Preset.Kinds)
        {
            writer.Int(kind.Height);
            writer.Int(kind.Width);
            writer.Int(kind.Count);
        }
        writer.ULong(state.Opened);
        writer.Int(state.Discovered.Length);
        foreach (Placement item in state.Discovered)
        {
            writer.Int(item.Kind);
            writer.ULong(item.Mask);
        }
        SHA256.HashData(bytes[..writer.Position], hash);
    }

    internal static bool MatchesRetainedPlan(
        PolicyMemory memory,
        ReadOnlySpan<int> order,
        int cursor
    ) =>
        memory is L15PolicyMemory retained
            ? cursor == retained.Cursor && order.SequenceEqual(retained.Order)
            : cursor == 0 && order.IsEmpty;

    public static byte[] HashMemory(PolicyMemory memory) => HashMemoryWithState(memory, default);

    private static byte[] HashMemoryWithState(PolicyMemory memory, ReadOnlySpan<byte> stateHash)
    {
        var hash = new byte[SHA256.HashSizeInBytes];
        HashMemory(memory, hash, stateHash);
        return hash;
    }

    internal static void HashMemory(
        PolicyMemory memory,
        Span<byte> hash,
        ReadOnlySpan<byte> knownStateHash = default
    )
    {
        ReadOnlySpan<int> order = memory is L15PolicyMemory retained ? retained.Order : default;
        if (order.Length > Cells.Count)
            throw new ArgumentException("Policy order exceeds board size.", nameof(memory));
        Span<byte> bytes = stackalloc byte[64 + Cells.Count * 4];
        var writer = new Writer(bytes);
        writer.Int(1);
        writer.Int((int)memory.Strategy);
        writer.Int(memory.Generation);
        // Canonical semantic encoding is independent of the in-memory subtype layout.
        writer.Byte(memory is L06PolicyMemory { SecondDiscovery: true } ? (byte)1 : (byte)0);
        writer.Int(memory is L15PolicyMemory positioned ? positioned.Cursor : 0);
        writer.Int(order.Length);
        foreach (int cell in order)
            writer.Int(cell);
        writer.Byte(memory.BoundState is null ? (byte)0 : (byte)1);
        if (memory.BoundState is { } state)
        {
            if (knownStateHash.IsEmpty)
            {
                Span<byte> stateHash = stackalloc byte[SHA256.HashSizeInBytes];
                HashState(state, stateHash);
                writer.Bytes(stateHash);
            }
            else
                writer.Bytes(knownStateHash);
        }
        SHA256.HashData(bytes[..writer.Position], hash);
    }

    internal static byte[] ExtendTrace(ReadOnlySpan<byte> previous, RunEvent value)
    {
        var hash = new byte[SHA256.HashSizeInBytes];
        ExtendTrace(previous, value, hash);
        return hash;
    }

    internal static void ExtendTrace(ReadOnlySpan<byte> previous, RunEvent value, Span<byte> hash)
    {
        Validate(value);
        int length = FixedSize + value.DraftOrder.Length * 4;
        Span<byte> bytes = stackalloc byte[32 + FixedSize + Cells.Count * 4];
        previous.CopyTo(bytes);
        Encode(value, logical: true, bytes[32..]);
        SHA256.HashData(bytes[..(32 + length)], hash);
    }

    private ref struct Writer
    {
        private readonly Span<byte> bytes;

        public Writer(Span<byte> bytes) => this.bytes = bytes;

        public int Position;

        public void Byte(byte value) => bytes[Position++] = value;

        public void Int(int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes[Position..], value);
            Position += 4;
        }

        public void ULong(ulong value)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[Position..], value);
            Position += 8;
        }

        public void Bytes(scoped ReadOnlySpan<byte> value)
        {
            value.CopyTo(bytes[Position..]);
            Position += value.Length;
        }

        public void Guid(Guid value)
        {
            value.TryWriteBytes(bytes[Position..]);
            Position += 16;
        }
    }

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> bytes;

        public Reader(ReadOnlySpan<byte> bytes) => this.bytes = bytes;

        private int position;

        public byte Byte() => bytes[position++];

        public int Int()
        {
            int value = BinaryPrimitives.ReadInt32LittleEndian(bytes[position..]);
            position += 4;
            return value;
        }

        public ulong ULong()
        {
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(bytes[position..]);
            position += 8;
            return value;
        }

        public ReadOnlySpan<byte> Bytes(int length)
        {
            var value = bytes.Slice(position, length);
            position += length;
            return value;
        }

        public Guid Guid() => new(Bytes(16));
    }
}
