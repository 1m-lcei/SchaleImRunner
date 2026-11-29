using System.Numerics;

namespace SchaleImRunner.Model;

public sealed class PublicState
{
    private readonly Placement[] discovered;
    private readonly int remainingOffset;
    public Preset Preset { get; }
    public ulong Opened { get; }
    public ReadOnlySpan<Placement> Discovered => discovered;
    public ulong Revealed { get; }
    public ulong Unknown => Cells.All & ~(Opened | Revealed);
    public ulong KnownUnopened => Revealed & ~Opened;
    public ulong Empty => Opened & ~Revealed;
    public ReadOnlySpan<int> Remaining => Preset.RemainingAt(remainingOffset);
    public int RemainingCount
    {
        get
        {
            var remaining = Remaining;
            return remaining[0] + remaining[1] + remaining[2];
        }
    }
    public int Generation => BitOperations.PopCount(Opened);
    public int EmptyOpens => BitOperations.PopCount(Empty);
    public bool IsInitial => Opened == 0;
    public bool IsComplete => BitOperations.PopCount(Opened & Revealed) == Preset.Area;

    public PublicState(
        Preset preset,
        ulong opened = 0,
        ReadOnlySpan<Placement> discovered = default
    )
    {
        ArgumentNullException.ThrowIfNull(preset);
        Cells.Validate(opened);
        Preset = preset;
        Opened = opened;
        this.discovered = discovered.ToArray();
        Array.Sort(
            this.discovered,
            static (left, right) =>
            {
                int kind = left.Kind.CompareTo(right.Kind);
                return kind != 0 ? kind : left.Mask.CompareTo(right.Mask);
            }
        );
        Span<int> remaining = stackalloc int[3];
        for (int i = 0; i < remaining.Length; i++)
            remaining[i] = preset.Kinds[i].Count;
        ulong revealed = 0;
        foreach (var placement in Discovered)
        {
            preset.Validate(placement);
            if ((placement.Mask & revealed) != 0 || (placement.Mask & opened) == 0)
                throw new ArgumentException(
                    "Discovered items must be disjoint and each must have been hit.",
                    nameof(discovered)
                );
            if (--remaining[placement.Kind] < 0)
                throw new ArgumentException(
                    "Too many discovered items of a kind.",
                    nameof(discovered)
                );
            revealed |= placement.Mask;
        }
        Revealed = revealed;
        remainingOffset = preset.RemainingOffset(remaining[0], remaining[1], remaining[2]);
    }

    private PublicState(PublicState source, ulong opened)
    {
        Preset = source.Preset;
        Opened = opened;
        discovered = source.discovered;
        remainingOffset = source.remainingOffset;
        Revealed = source.Revealed;
    }

    private PublicState(PublicState source, ulong opened, Placement hit)
    {
        if (source.Remaining[hit.Kind] == 0)
            throw new ArgumentException("Too many discovered items of a kind.", nameof(source));
        Preset = source.Preset;
        Opened = opened;
        Revealed = source.Revealed | hit.Mask;
        remainingOffset = source.remainingOffset - Preset.RemainingStride(hit.Kind);
        discovered = new Placement[source.discovered.Length + 1];
        int position = 0;
        while (position < source.discovered.Length)
        {
            var previous = source.discovered[position];
            if (previous.Kind > hit.Kind || previous.Kind == hit.Kind && previous.Mask > hit.Mask)
                break;
            position++;
        }
        source.discovered.AsSpan(0, position).CopyTo(discovered);
        discovered[position] = hit;
        source.discovered.AsSpan(position).CopyTo(discovered.AsSpan(position + 1));
    }

    public PublicState Observe(int cell, Placement? item)
    {
        bool discovery = ValidateObservation(cell, item);
        return ObserveValidated(cell, item, discovery, recover: false);
    }

    internal bool ValidateObservation(int cell, Placement? item)
    {
        ulong bit = Cells.Bit(cell);
        if (IsComplete || (Opened & bit) != 0)
            ThrowHelper.ThrowIfInvalidOperation(
                "Only an unopened cell before completion can be opened."
            );
        if (item is not { } hit)
        {
            if ((Revealed & bit) != 0)
                throw new ArgumentException(
                    "A revealed item cannot yield an empty observation.",
                    nameof(item)
                );
            return false;
        }
        Preset.Validate(hit);
        if ((hit.Mask & bit) == 0 || (hit.Mask & Empty) != 0)
            throw new ArgumentException(
                "Hit contradicts the opened cell or an earlier empty observation.",
                nameof(item)
            );
        if (Discovered.Contains(hit))
            return false;
        if ((hit.Mask & Revealed) != 0)
            throw new ArgumentException(
                "New item overlaps a previously revealed item.",
                nameof(item)
            );
        if (Remaining[hit.Kind] == 0)
            throw new ArgumentException("Too many discovered items of a kind.", nameof(item));
        return true;
    }

    // Callers validate before interning so repeated and terminal continuations need no child object.
    internal PublicState ObserveValidated(int cell, Placement? item, bool discovery, bool recover)
    {
        ulong opened = Opened | Cells.Bit(cell);
        if (recover)
            opened |= Revealed | (item?.Mask ?? 0);
        return discovery ? new(this, opened, item!.Value) : new(this, opened);
    }

    // Hypothetical continuation counts every known recovery cell, without adding a discovery.
    public PublicState RecoverAll() => KnownUnopened == 0 ? this : new(this, Opened | Revealed);

    public bool ValueEquals(PublicState other) =>
        other is not null
        && Preset.ValueEquals(other.Preset)
        && Opened == other.Opened
        && Discovered.SequenceEqual(other.Discovered);
}

public sealed class Observation
{
    public PublicState Before { get; }
    public PublicState After { get; }
    public int Cell { get; }
    public Placement? Item { get; }
    public bool IsDiscovery => Item is { } item && !Before.Discovered.Contains(item);
    public bool IsRecovery => (Before.KnownUnopened & Cells.Bit(Cell)) != 0;

    public Observation(PublicState before, int cell, Placement? item)
    {
        ArgumentNullException.ThrowIfNull(before);
        Before = before;
        Cell = cell;
        Item = item;
        After = before.Observe(cell, item);
    }
}
