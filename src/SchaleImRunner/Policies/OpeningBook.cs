using System.Buffers;
using System.Collections.Frozen;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public readonly record struct OpeningBookMove(ulong Key, ulong G, int Cell);

/// <summary>Public posterior decisions; recovery moves are deliberately not stored.</summary>
public sealed class OpeningBook
{
    private readonly FrozenDictionary<ulong, OpeningBookMove> entries;
    private readonly OpeningBookMove[] moves;
    private readonly byte[] hash;

    internal OpeningBook(
        Preset preset,
        StrategyId strategy,
        int depth,
        ReadOnlySpan<OpeningBookMove> moves
    )
    {
        if (!SupportsStrategy(strategy) || depth is < 1 or > Cells.Count || preset.Id.Length > 4096)
            throw new InvalidDataException("Unsupported opening book identity.");
        Preset = preset;
        Strategy = strategy;
        Depth = depth;
        this.moves = moves.ToArray();
        if (this.moves.Length < 1)
            throw new InvalidDataException("Invalid opening book entry count.");
        Array.Sort(this.moves, static (left, right) => left.Key.CompareTo(right.Key));
        int initialCount = 0;
        foreach (var kind in preset.Kinds)
            initialCount += kind.Count;
        ulong previous = 0;
        foreach (var move in this.moves)
        {
            ulong blocked = move.Key & Cells.All;
            int remainingCount = 0;
            long remainingArea = 0,
                foundArea = 0;
            for (int kind = 0; kind < 3; kind++)
            {
                int remaining = (int)(move.Key >> (45 + kind * 6) & 63);
                if (remaining > preset.Kinds[kind].Count)
                    throw new InvalidDataException("Book remaining count exceeds its preset.");
                remainingCount += remaining;
                long area = preset.Kinds[kind].Height * preset.Kinds[kind].Width;
                remainingArea += remaining * area;
                foundArea += (preset.Kinds[kind].Count - remaining) * area;
            }
            if (
                (move.Key >> 63) != 0
                || remainingCount == 0
                || move.Key <= previous
                || BitOperations.PopCount(blocked) - foundArea + initialCount - remainingCount
                    >= depth
                || remainingArea > Cells.Count - BitOperations.PopCount(blocked)
                || foundArea > BitOperations.PopCount(blocked)
                || move.G == 0
                || (move.G & ~Cells.All) != 0
                || (move.G & blocked) != 0
                || move.Cell is < 0 or >= Cells.Count
                || (move.G & (1UL << move.Cell)) == 0
            )
                throw new InvalidDataException("Invalid or duplicate opening book move.");
            previous = move.Key;
        }
        entries = this.moves.ToFrozenDictionary(move => move.Key);
        if (!entries.ContainsKey(Key(new PublicState(preset))))
            throw new InvalidDataException("Opening book is missing its initial state.");
        var payload = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(payload))
            WritePayload(writer);
        hash = new byte[64];
        if (!Convert.TryToHexStringLower(SHA256.HashData(payload.WrittenSpan), hash, out _))
            ThrowHelper.ThrowIfInvalidOperation("Unable to encode opening book hash.");
    }

    public Preset Preset { get; }
    public StrategyId Strategy { get; }
    public int Depth { get; }
    public int EntryCount => entries.Count;
    public ReadOnlySpan<byte> Hash => hash;
    public long EstimatedBytes => checked(4096L + EntryCount * 96L);

    internal static bool SupportsStrategy(StrategyId strategy) =>
        strategy is StrategyId.P01 or StrategyId.C06 or StrategyId.L08 or StrategyId.G10;

    public bool TryGet(PublicState state, out OpeningBookMove move)
    {
        if (!Preset.ValueEquals(state.Preset))
            ThrowHelper.ThrowIfInvalidOperation("Opening book preset mismatch.");
        move = default;
        return state.KnownUnopened == 0 && entries.TryGetValue(Key(state), out move);
    }

    internal static ulong Key(PublicState state) =>
        (Cells.All & ~state.Unknown)
        | ((ulong)state.Remaining[0] << 45)
        | ((ulong)state.Remaining[1] << 51)
        | ((ulong)state.Remaining[2] << 57);

    private void WritePayload(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("Version"u8, 1);
        writer.WriteString("Preset"u8, Preset.Id);
        writer.WriteStartArray("Kinds"u8);
        foreach (var kind in Preset.Kinds)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(kind.Height);
            writer.WriteNumberValue(kind.Width);
            writer.WriteNumberValue(kind.Count);
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.WriteNumber("Strategy"u8, (int)Strategy);
        writer.WriteString("Definition"u8, StrategyDefinitions.Get(Strategy));
        writer.WriteString("Profile"u8, Policy.RuntimeProfile);
        if (Strategy == StrategyId.L08)
            writer.WriteString("NumericProfile"u8, ObservationBundle.NumericProfile);
        writer.WriteNumber("Depth"u8, Depth);
        writer.WriteStartArray("Entries"u8);
        foreach (var move in moves)
        {
            writer.WriteStartObject();
            writer.WriteNumber("Key"u8, move.Key);
            writer.WriteNumber("G"u8, move.G);
            writer.WriteNumber("Cell"u8, move.Cell);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public byte[] ToUtf8()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("Payload"u8);
            WritePayload(writer);
            writer.WriteString("Sha256"u8, hash);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public void Save(string path)
    {
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        byte[] bytes = ToUtf8();
        if (File.Exists(full))
        {
            if (!ReadBytes(full).AsSpan().SequenceEqual(bytes))
                throw new IOException("An existing opening book has different bytes.");
            return;
        }
        string temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (
                var file = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temporary, full, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static byte[] ReadBytes(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < 1 || file.Length > Array.MaxLength)
            throw new InvalidDataException("Invalid opening book file size.");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    public static OpeningBook Load(string path)
    {
        try
        {
            return Parse(ReadBytes(path));
        }
        catch (Exception error)
            when (error
                    is JsonException
                        or ArgumentException
                        or OverflowException
                        or FormatException
            )
        {
            throw new InvalidDataException("Invalid opening book document.", error);
        }
    }

    private static OpeningBook Parse(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        Read(ref reader, JsonTokenType.StartObject);
        Property(ref reader, "Payload"u8);
        Read(ref reader, JsonTokenType.StartObject);
        Property(ref reader, "Version"u8);
        Read(ref reader, JsonTokenType.Number);
        if (reader.GetInt32() != 1)
            throw new InvalidDataException("Unknown opening book version.");
        Property(ref reader, "Preset"u8);
        Read(ref reader, JsonTokenType.String);
        byte[] id = Text(ref reader, 4096);
        Property(ref reader, "Kinds"u8);
        Read(ref reader, JsonTokenType.StartArray);
        var kinds = new ItemKind[3];
        for (int kind = 0; kind < kinds.Length; kind++)
        {
            Read(ref reader, JsonTokenType.StartArray);
            Read(ref reader, JsonTokenType.Number);
            int height = reader.GetInt32();
            Read(ref reader, JsonTokenType.Number);
            int width = reader.GetInt32();
            Read(ref reader, JsonTokenType.Number);
            int count = reader.GetInt32();
            Read(ref reader, JsonTokenType.EndArray);
            kinds[kind] = new(height, width, count);
        }
        Read(ref reader, JsonTokenType.EndArray);
        Property(ref reader, "Strategy"u8);
        Read(ref reader, JsonTokenType.Number);
        var strategy = (StrategyId)reader.GetInt32();
        if (!SupportsStrategy(strategy))
            throw new InvalidDataException("Unsupported opening book strategy.");
        Property(ref reader, "Definition"u8);
        Read(ref reader, JsonTokenType.String);
        if (!reader.ValueTextEquals(StrategyDefinitions.Get(strategy)))
            throw new InvalidDataException("Opening book strategy definition mismatch.");
        Property(ref reader, "Profile"u8);
        Read(ref reader, JsonTokenType.String);
        if (!reader.ValueTextEquals(Policy.RuntimeProfile))
            throw new InvalidDataException("Opening book runtime profile mismatch.");
        if (strategy == StrategyId.L08)
        {
            Property(ref reader, "NumericProfile"u8);
            Read(ref reader, JsonTokenType.String);
            if (!reader.ValueTextEquals(ObservationBundle.NumericProfile))
                throw new InvalidDataException(
                    "Opening book observation numeric profile mismatch."
                );
        }
        Property(ref reader, "Depth"u8);
        Read(ref reader, JsonTokenType.Number);
        int depth = reader.GetInt32();
        Property(ref reader, "Entries"u8);
        Read(ref reader, JsonTokenType.StartArray);
        var moves = new List<OpeningBookMove>();
        while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
        {
            if (moves.Count == Array.MaxLength)
                throw new InvalidDataException("Opening book entry count exceeds array limits.");
            Property(ref reader, "Key"u8);
            Read(ref reader, JsonTokenType.Number);
            ulong key = reader.GetUInt64();
            Property(ref reader, "G"u8);
            Read(ref reader, JsonTokenType.Number);
            ulong g = reader.GetUInt64();
            Property(ref reader, "Cell"u8);
            Read(ref reader, JsonTokenType.Number);
            int cell = reader.GetInt32();
            Read(ref reader, JsonTokenType.EndObject);
            moves.Add(new(key, g, cell));
        }
        if (reader.TokenType != JsonTokenType.EndArray)
            throw new InvalidDataException("Invalid opening book entries.");
        Read(ref reader, JsonTokenType.EndObject);
        Property(ref reader, "Sha256"u8);
        Read(ref reader, JsonTokenType.String);
        byte[] expectedHash = Text(ref reader, 64);
        Read(ref reader, JsonTokenType.EndObject);
        if (reader.Read())
            throw new InvalidDataException("Trailing opening book data.");
        var book = new OpeningBook(
            new Preset(id, kinds),
            strategy,
            depth,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(moves)
        );
        if (!book.Hash.SequenceEqual(expectedHash))
            throw new InvalidDataException("Opening book SHA256 mismatch.");
        if (!book.ToUtf8().AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("Opening book is not canonical.");
        return book;
    }

    private static byte[] Text(ref Utf8JsonReader reader, int maximumBytes)
    {
        if (reader.ValueSpan.Length > maximumBytes * 6)
            throw new InvalidDataException("Opening book text exceeds its limit.");
        byte[] value = new byte[reader.ValueSpan.Length];
        int length = reader.CopyString(value);
        if (length > maximumBytes)
            throw new InvalidDataException("Opening book text exceeds its limit.");
        return value.AsSpan(0, length).ToArray();
    }

    private static void Property(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        Read(ref reader, JsonTokenType.PropertyName);
        if (!reader.ValueTextEquals(name))
            throw new InvalidDataException("Unexpected opening book property.");
    }

    private static void Read(ref Utf8JsonReader reader, JsonTokenType type)
    {
        if (!reader.Read() || reader.TokenType != type)
            throw new InvalidDataException("Invalid opening book structure.");
    }
}

public sealed class OpeningBookCatalog
{
    private readonly OpeningBook[] books;

    public OpeningBookCatalog(params OpeningBook[] books)
    {
        this.books = books.ToArray();
        for (int index = 0; index < books.Length; index++)
        for (int previous = 0; previous < index; previous++)
            if (
                books[index].Strategy == books[previous].Strategy
                && books[index].Preset.Id.SequenceEqual(books[previous].Preset.Id)
            )
                throw new InvalidDataException("Duplicate preset/strategy opening books.");
    }

    public long EstimatedBytes => books.Sum(book => book.EstimatedBytes);

    // Reserve UTF-8 input, arrays and the frozen lookup before parsing.
    public static long EstimateDirectoryBytes(string directory) =>
        Directory
            .GetFiles(directory, "*.book.json")
            .Sum(path => checked(new FileInfo(path).Length * 8 + 8192));

    public static OpeningBookCatalog LoadDirectory(string directory) =>
        LoadDirectory(directory, out _);

    private static OpeningBookCatalog LoadDirectory(string directory, out string[] files)
    {
        files = Directory.GetFiles(directory, "*.book.json");
        Array.Sort(files, StringComparer.Ordinal);
        if (files.Length == 0)
            throw new InvalidDataException("The directory contains no opening books.");
        var books = new OpeningBook[files.Length];
        for (int index = 0; index < files.Length; index++)
            books[index] = OpeningBook.Load(files[index]);
        return new(books);
    }

    internal static IEnumerable<(string Path, OpeningBook Book)> LoadForVerification(
        string directory
    )
    {
        var catalog = LoadDirectory(directory, out var paths);
        Manifest? manifest;
        try
        {
            using var input = File.OpenRead(Path.Combine(directory, "manifest.json"));
            manifest =
                JsonSerializer.Deserialize<Manifest>(input, JsonSerializerOptions.Strict)
                ?? throw new InvalidDataException("Opening book manifest is empty.");
        }
        catch (FileNotFoundException)
        {
            return paths.Zip(catalog.books);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid opening book manifest.", error);
        }

        if (manifest.Files.Length != paths.Length)
            throw new InvalidDataException("Opening book inventory differs from manifest.");
        long entries = 0,
            bytes = 0;
        int index = 0;
        foreach (var file in manifest.Files.OrderBy(file => file?.File, StringComparer.Ordinal))
        {
            string path = paths[index];
            var book = catalog.books[index++];
            if (file is null || file.File != Path.GetFileName(path))
                throw new InvalidDataException(
                    $"Opening book inventory differs from manifest at {path}."
                );
            // Load rejects noncanonical book files, so this is the exact verified file content.
            byte[] content = book.ToUtf8();
            if (
                file.Entries != book.EntryCount
                || file.Bytes != content.Length
                || manifest.Depth != book.Depth
                || !string.Equals(
                    file.Sha256,
                    Convert.ToHexString(SHA256.HashData(content)),
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new InvalidDataException(
                    $"Opening book metadata or SHA-256 differs from manifest for {file.File}."
                );
            entries += book.EntryCount;
            bytes += content.Length;
        }
        if (manifest.TotalEntries != entries || manifest.TotalBytes != bytes)
            throw new InvalidDataException("Opening book totals differ from manifest.");
        return paths.Zip(catalog.books);
    }

    private sealed record Manifest(
        int Depth,
        long TotalEntries,
        long TotalBytes,
        ManifestFile[] Files
    );

    private sealed record ManifestFile(string File, int Entries, long Bytes, string Sha256);

    internal OpeningBook[] ForPreset(Preset preset)
    {
        var matching = new List<OpeningBook>();
        foreach (var book in books)
            if (book.Preset.Id.SequenceEqual(preset.Id))
            {
                if (!book.Preset.ValueEquals(preset))
                    throw new InvalidDataException("Opening book preset profile mismatch.");
                matching.Add(book);
            }
        return matching.ToArray();
    }
}
