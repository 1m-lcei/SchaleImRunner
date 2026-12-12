using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Execution;

public sealed class RunPlan
{
    private readonly ImmutableArray<StrategyId> strategies;
    private readonly byte[] semanticId;
    private readonly byte[] identity;
    public Guid RunId { get; }
    public BoardPlan Boards { get; }
    public ImmutableArray<Preset> Presets => Boards.Presets;
    public ImmutableArray<StrategyId> Strategies => strategies;
    public int BoardsPerPreset => Boards.BoardsPerPreset;
    public int PlannedGames { get; }
    public ReadOnlySpan<byte> SemanticId => semanticId;
    public ReadOnlySpan<byte> Identity => identity;
    internal ReadOnlyMemory<byte> IdentityMemory => identity;

    public RunPlan(
        ulong seed,
        ImmutableArray<Preset> presets,
        ImmutableArray<StrategyId> strategies,
        int boardsPerPreset,
        Guid? runId = null
    )
    {
        Boards = new(seed, presets, boardsPerPreset);
        if (strategies.IsDefaultOrEmpty)
            throw new ArgumentException("At least one strategy is required.");
        this.strategies = StrategyDefinitions.Canonicalize(strategies);
        PlannedGames = checked(presets.Length * boardsPerPreset * strategies.Length);
        RunId = runId ?? Guid.NewGuid();
        if (RunId == Guid.Empty)
            throw new ArgumentException("A nonempty run ID is required.");
        semanticId = Semantics.SemanticId.ForRun(Presets, this.strategies);
        identity = SHA256.HashData(ToUtf8());
    }

    public byte[] ToUtf8()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("format"u8, "schaleim-run-plan/v1"u8);
            writer.WriteString("runId"u8, RunId);
            writer.WriteNumber("seed"u8, Boards.RootSeed);
            writer.WriteNumber("boardsPerPreset"u8, BoardsPerPreset);
            writer.WriteString("semanticId"u8, semanticId);
            writer.WriteStartArray("presets"u8);
            foreach (var preset in Presets)
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, preset.Id);
                writer.WriteStartArray("kinds"u8);
                foreach (var kind in preset.Kinds)
                {
                    writer.WriteStartArray();
                    writer.WriteNumberValue(kind.Height);
                    writer.WriteNumberValue(kind.Width);
                    writer.WriteNumberValue(kind.Count);
                    writer.WriteEndArray();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("strategies"u8);
            foreach (var strategy in strategies)
                writer.WriteNumberValue((int)strategy);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (buffer.WrittenCount > 65536)
            throw new ArgumentException("Run plan exceeds 64 KiB.");
        return buffer.WrittenSpan.ToArray();
    }

    public void Save(string path)
    {
        byte[] bytes = ToUtf8();
        using var file = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.Read
        );
        file.Write(bytes);
        file.Flush(true);
        file.Position = 0;
        byte[] actual = new byte[bytes.Length];
        file.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(bytes))
            throw new IOException("Plan readback failed.");
    }

    public static RunPlan Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > 65536)
            throw new InvalidDataException("Invalid plan size.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return Parse(bytes);
    }

    public static RunPlan Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 65536)
            throw new InvalidDataException("Invalid plan size.");
        var reader = new Utf8JsonReader(bytes);
        Read(ref reader, JsonTokenType.StartObject);
        Property(ref reader, "format"u8);
        Read(ref reader, JsonTokenType.String);
        if (!reader.ValueTextEquals("schaleim-run-plan/v1"u8))
            throw new InvalidDataException("Unknown plan version.");
        Property(ref reader, "runId"u8);
        Read(ref reader, JsonTokenType.String);
        Guid id = reader.GetGuid();
        Property(ref reader, "seed"u8);
        Read(ref reader, JsonTokenType.Number);
        ulong seed = reader.GetUInt64();
        Property(ref reader, "boardsPerPreset"u8);
        Read(ref reader, JsonTokenType.Number);
        int count = reader.GetInt32();
        Property(ref reader, "semanticId"u8);
        Read(ref reader, JsonTokenType.String);
        byte[] semantic = Text(ref reader);
        Property(ref reader, "presets"u8);
        Read(ref reader, JsonTokenType.StartArray);
        int presetMask = 0;
        ImmutableArray<Preset>.Builder? customPresets = null;
        Span<ItemKind> kinds = stackalloc ItemKind[3];
        while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
        {
            Property(ref reader, "id"u8);
            Read(ref reader, JsonTokenType.String);
            Preset? registered = null;
            foreach (var candidate in Model.Presets.All)
                if (reader.ValueTextEquals(candidate.Id))
                {
                    registered = candidate;
                    break;
                }
            byte[]? name = registered is null ? Text(ref reader) : null;
            Property(ref reader, "kinds"u8);
            Read(ref reader, JsonTokenType.StartArray);
            for (int k = 0; k < 3; k++)
            {
                Read(ref reader, JsonTokenType.StartArray);
                Read(ref reader, JsonTokenType.Number);
                int h = reader.GetInt32();
                Read(ref reader, JsonTokenType.Number);
                int w = reader.GetInt32();
                Read(ref reader, JsonTokenType.Number);
                int n = reader.GetInt32();
                Read(ref reader, JsonTokenType.EndArray);
                kinds[k] = new(h, w, n);
            }
            Read(ref reader, JsonTokenType.EndArray);
            Read(ref reader, JsonTokenType.EndObject);
            if (registered is not null && registered.Kinds.SequenceEqual(kinds))
            {
                int bit = 1 << Model.Presets.All.IndexOf(registered);
                if ((presetMask & bit) != 0)
                    throw new ArgumentException("Unique preset IDs are required.");
                presetMask |= bit;
                customPresets?.Add(registered);
            }
            else
            {
                if (customPresets is null)
                {
                    // Only unregistered definitions need a new roster; registered selections reuse the catalog.
                    customPresets = ImmutableArray.CreateBuilder<Preset>();
                    for (int i = 0; i < Model.Presets.All.Length; i++)
                        if ((presetMask & (1 << i)) != 0)
                            customPresets.Add(Model.Presets.All[i]);
                }
                customPresets.Add(new(name is null ? registered!.Id : name, kinds));
            }
        }
        if (reader.TokenType != JsonTokenType.EndArray)
            throw new InvalidDataException("Invalid presets.");
        Property(ref reader, "strategies"u8);
        Read(ref reader, JsonTokenType.StartArray);
        int strategyMask = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.Number)
        {
            var strategy = (StrategyId)reader.GetInt32();
            _ = StrategyDefinitions.Get(strategy);
            int bit = 1 << (int)strategy;
            if ((strategyMask & bit) != 0)
                throw new ArgumentException("Duplicate strategy.");
            strategyMask |= bit;
        }
        if (reader.TokenType != JsonTokenType.EndArray)
            throw new InvalidDataException("Invalid strategies.");
        Read(ref reader, JsonTokenType.EndObject);
        if (reader.Read())
            throw new InvalidDataException("Trailing plan data.");
        var plan = new RunPlan(
            seed,
            customPresets?.DrainToImmutable() ?? Model.Presets.FromMask(presetMask),
            StrategyDefinitions.FromMask(strategyMask),
            count,
            id
        );
        if (!plan.SemanticId.SequenceEqual(semantic))
            throw new InvalidDataException("Run semantics differ.");
        if (!plan.ToUtf8().AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("Plan is not canonical.");
        return plan;
    }

    private static byte[] Text(ref Utf8JsonReader reader)
    {
        byte[] value = new byte[reader.ValueSpan.Length];
        int length = reader.CopyString(value);
        return length == value.Length ? value : value.AsSpan(0, length).ToArray();
    }

    private static void Property(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        Read(ref reader, JsonTokenType.PropertyName);
        if (!reader.ValueTextEquals(name))
            throw new InvalidDataException("Unexpected plan property.");
    }

    private static void Read(ref Utf8JsonReader reader, JsonTokenType type)
    {
        if (!reader.Read() || reader.TokenType != type)
            throw new InvalidDataException("Invalid plan structure.");
    }
}

public enum RunDevice
{
    Cpu,
    Cuda,
}

public sealed record RunOptions
{
    public string? OpeningBookDirectory { get; init; }
    public RunDevice Device { get; init; } = RunDevice.Cpu;
    public int Workers { get; init; } = 8;
    public int ActiveGames { get; init; } = 64;
    public int ContinuationRoots { get; init; } = 2;
    public long CacheBytes { get; init; } = 256L << 20;
    public TimeSpan? TimeLimit { get; init; }
    public bool VerifySelections { get; init; }
    public string? ExportTablesDirectory { get; init; }
    internal bool ReverseOrder { get; init; }
    internal int CheckpointEvents { get; init; } = 1024;
    internal Action<RunEvent>? EventCommitted { get; init; }

    internal void Validate()
    {
        ThrowHelper.ThrowIfEnumIsUndefined(Device);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(Workers);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Workers, 8);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ActiveGames);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ActiveGames, 64);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ContinuationRoots);
        ArgumentOutOfRangeException.ThrowIfNegative(CacheBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(CheckpointEvents);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(CheckpointEvents, 1024);
        ThrowHelper.ThrowIfLessThanOrEqual(TimeLimit, TimeSpan.Zero);
        if (TimeLimit is { } duration)
            ArgumentOutOfRangeException.ThrowIfGreaterThan(
                duration,
                TimeSpan.FromMilliseconds(uint.MaxValue - 1),
                nameof(TimeLimit)
            );
    }
}
