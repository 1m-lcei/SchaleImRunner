using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using SchaleImRunner.Model;

namespace SchaleImRunner.Execution;

public sealed class GameController
{
    private ImmutableArray<Placement> board;
    public PublicState State { get; private set; }

    public GameController(Preset preset, ReadOnlySpan<Placement> items)
        : this(preset, ImmutableArray.Create(items)) { }

    [OverloadResolutionPriority(1)]
    public GameController(Preset preset, ImmutableArray<Placement> items)
    {
        ArgumentNullException.ThrowIfNull(preset);
        board = items.IsDefault ? [] : items;
        Span<int> counts = stackalloc int[3];
        counts.Clear();
        ulong occupied = 0;
        foreach (var item in board)
        {
            preset.Validate(item);
            if ((occupied & item.Mask) != 0)
                throw new ArgumentException("Items overlap.", nameof(items));
            occupied |= item.Mask;
            counts[item.Kind]++;
        }
        for (int i = 0; i < counts.Length; i++)
            if (counts[i] != preset.Kinds[i].Count)
                throw new ArgumentException(
                    "Board does not have the preset's exact item counts.",
                    nameof(items)
                );
        State = new(preset);
    }

    public Observation Open(int cell)
    {
        ulong bit = Cells.Bit(cell);
        Placement? item = null;
        foreach (var candidate in board)
            if ((candidate.Mask & bit) != 0)
            {
                item = candidate;
                break;
            }
        var observation = new Observation(State, cell, item);
        State = observation.After;
        return observation;
    }

    internal void ReleaseCompletedBoard()
    {
        if (!State.IsComplete)
            ThrowHelper.ThrowIfInvalidOperation("An unfinished game still needs its hidden board.");
        // The final public state owns every placement; replay/report retention needs no hidden copy.
        board = [];
    }
}
