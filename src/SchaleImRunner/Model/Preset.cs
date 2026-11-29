using System.Buffers;
using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace SchaleImRunner.Model;

public readonly record struct ItemKind(int Height, int Width, int Count);

public readonly record struct Placement(int Kind, ulong Mask);

public sealed class Preset
{
    private readonly ItemKind[] kinds;
    private readonly byte[] id;
    private readonly int[] remainingCounts;
    public ReadOnlySpan<byte> Id => id;
    public ReadOnlySpan<ItemKind> Kinds => kinds;
    public int Area { get; }

    public Preset(ReadOnlySpan<byte> id, params ReadOnlySpan<ItemKind> kinds)
    {
        bool hasNonWhitespace = false;
        for (var remaining = id; !remaining.IsEmpty; )
        {
            if (
                Rune.DecodeFromUtf8(remaining, out var rune, out int consumed)
                != OperationStatus.Done
            )
                throw new ArgumentException("Preset ID must be valid UTF-8.", nameof(id));
            hasNonWhitespace |= !Rune.IsWhiteSpace(rune);
            remaining = remaining[consumed..];
        }
        if (!hasNonWhitespace)
            throw new ArgumentException("Preset ID must not be empty or whitespace.", nameof(id));
        Area = ValidateKinds(kinds);
        this.id = id.ToArray();
        this.kinds = kinds.ToArray();
        // One preset owns the immutable triples; public states keep only an offset into this table.
        remainingCounts = new int[
            (kinds[0].Count + 1) * (kinds[1].Count + 1) * (kinds[2].Count + 1) * 3
        ];
        int index = 0;
        for (int a = 0; a <= kinds[0].Count; a++)
        for (int b = 0; b <= kinds[1].Count; b++)
        for (int c = 0; c <= kinds[2].Count; c++)
        {
            remainingCounts[index++] = a;
            remainingCounts[index++] = b;
            remainingCounts[index++] = c;
        }
    }

    internal static int ValidateKinds(ReadOnlySpan<ItemKind> kinds)
    {
        if (kinds.Length != 3)
            throw new ArgumentException("Exactly three ordered kinds are required.", nameof(kinds));
        long area = 0;
        foreach (var kind in kinds)
        {
            if (kind.Height < 1 || kind.Width < 1 || kind.Count < 0 || kind.Count > Cells.Count)
                throw new ArgumentException("Invalid dimensions or count.", nameof(kinds));
            if (kind.Count == 0)
                continue;
            if (
                !(kind.Height <= Cells.Rows && kind.Width <= Cells.Columns)
                && !(kind.Width <= Cells.Rows && kind.Height <= Cells.Columns)
            )
                throw new ArgumentException("An item cannot fit the board.", nameof(kinds));
            area += (long)kind.Height * kind.Width * kind.Count;
        }
        if (area > Cells.Count)
            throw new ArgumentException("Items exceed the board area.", nameof(kinds));
        return (int)area;
    }

    internal ReadOnlySpan<int> RemainingAt(int offset) => remainingCounts.AsSpan(offset, 3);

    internal int RemainingOffset(int a, int b, int c) =>
        ((a * (kinds[1].Count + 1) + b) * (kinds[2].Count + 1) + c) * 3;

    internal int RemainingStride(int kind) =>
        kind switch
        {
            0 => (kinds[1].Count + 1) * (kinds[2].Count + 1) * 3,
            1 => (kinds[2].Count + 1) * 3,
            _ => 3,
        };

    public void Validate(Placement placement)
    {
        if ((uint)placement.Kind >= Kinds.Length)
            throw new ArgumentException("Unknown placement kind.", nameof(placement));
        var kind = Kinds[placement.Kind];
        if (placement.Mask == 0 || (placement.Mask & ~Cells.All) != 0)
            throw new ArgumentException("Placement must contain board cells.", nameof(placement));
        int first = Cells.First(placement.Mask);
        int last = 63 - System.Numerics.BitOperations.LeadingZeroCount(placement.Mask);
        int height = last / Cells.Columns - first / Cells.Columns + 1;
        int width = last % Cells.Columns - first % Cells.Columns + 1;
        if (
            !(
                (height == kind.Height && width == kind.Width)
                || (height == kind.Width && width == kind.Height)
            )
            || Cells.Rectangle(first / Cells.Columns, first % Cells.Columns, height, width)
                != placement.Mask
        )
            throw new ArgumentException(
                "Placement is not a rectangle of the specified kind.",
                nameof(placement)
            );
    }

    public bool ValueEquals(Preset other) =>
        other is not null && Id.SequenceEqual(other.Id) && Kinds.SequenceEqual(other.Kinds);
}

public static class Presets
{
    public const string DefaultIds = "PS09,PS10,PS11,PS13,PS17,PS18,PS20";

    private static readonly ImmutableArray<Preset> all =
    [
        new("PS09"u8, new(2, 3, 1), new(1, 3, 5), new(1, 2, 2)),
        new("PS10"u8, new(3, 3, 1), new(1, 4, 3), new(1, 2, 2)),
        new("PS11"u8, new(2, 3, 2), new(1, 3, 5), new(1, 2, 2)),
        new("PS13"u8, new(3, 3, 1), new(2, 2, 4), new(1, 2, 3)),
        new("PS17"u8, new(1, 2, 6), new(1, 3, 4), new(1, 4, 2)),
        new("PS18"u8, new(1, 2, 7), new(1, 3, 3), new(1, 4, 2)),
        new("PS20"u8, new(1, 2, 3), new(2, 2, 4), new(2, 4, 1)),
    ];

    public static ImmutableArray<Preset> All => all;

    private static readonly Dictionary<int, ImmutableArray<Preset>> selections = new();

    internal static ImmutableArray<Preset> FromMask(
        int mask,
        ImmutableArray<Preset> supplied = default
    )
    {
        if (mask == (1 << all.Length) - 1)
            return all;
        lock (selections)
        {
            if (selections.TryGetValue(mask, out var existing))
                return existing;
            if (!supplied.IsDefault)
            {
                var ordered = supplied.Sort(
                    static (left, right) => left.Id.SequenceCompareTo(right.Id)
                );
                selections.Add(mask, ordered);
                return ordered;
            }
            var values = new Preset[BitOperations.PopCount((uint)mask)];
            int next = 0;
            for (int i = 0; i < all.Length; i++)
                if ((mask & (1 << i)) != 0)
                    values[next++] = all[i];
            var selection = ImmutableCollectionsMarshal.AsImmutableArray(values);
            selections.Add(mask, selection);
            return selection;
        }
    }

    public static ImmutableArray<Preset> Select(string text)
    {
        if (text == DefaultIds)
            return all;
        int mask = 0;
        foreach (string name in text.Split(',', StringSplitOptions.TrimEntries))
        {
            int index = all.IndexOf(Get(Encoding.UTF8.GetBytes(name)));
            int bit = 1 << index;
            if ((mask & bit) != 0)
                throw new ArgumentException("Unique preset IDs are required.", nameof(text));
            mask |= bit;
        }
        return FromMask(mask);
    }

    internal static ImmutableArray<Preset> Canonicalize(ImmutableArray<Preset> presets)
    {
        if (presets.IsDefaultOrEmpty)
            throw new ArgumentException("At least one preset is required.", nameof(presets));
        if (presets == all)
            return all;
        int mask = 0;
        bool registered = true;
        foreach (var preset in presets)
        {
            ArgumentNullException.ThrowIfNull(preset);
            int index = -1;
            for (int i = 0; i < all.Length; i++)
                if (all[i].ValueEquals(preset))
                {
                    index = i;
                    break;
                }
            if (index < 0)
            {
                registered = false;
                continue;
            }
            int bit = 1 << index;
            if ((mask & bit) != 0)
                throw new ArgumentException("Unique preset IDs are required.", nameof(presets));
            mask |= bit;
        }
        if (registered)
            return FromMask(mask, presets);
        var ordered = presets.Sort(static (left, right) => left.Id.SequenceCompareTo(right.Id));
        for (int i = 1; i < ordered.Length; i++)
            if (ordered[i - 1].Id.SequenceEqual(ordered[i].Id))
                throw new ArgumentException("Unique preset IDs are required.", nameof(presets));
        return ordered;
    }

    public static Preset Get(ReadOnlySpan<byte> id)
    {
        foreach (var preset in all)
            if (preset.Id.SequenceEqual(id))
                return preset;
        throw new ArgumentException($"Unknown preset: {Encoding.UTF8.GetString(id)}", nameof(id));
    }
}
