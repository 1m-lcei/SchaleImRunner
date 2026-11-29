using System.Collections.Immutable;
using SchaleImRunner.Model;

namespace SchaleImRunner.Execution;

public sealed class BoardPlan
{
    private readonly ImmutableArray<Preset> presets;
    private readonly byte[] semanticId;
    public ulong RootSeed { get; }
    public int BoardsPerPreset { get; }
    public ImmutableArray<Preset> Presets => presets;
    public ReadOnlySpan<byte> SemanticId => semanticId;

    public BoardPlan(ulong rootSeed, ImmutableArray<Preset> presets, int boardsPerPreset)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(boardsPerPreset);
        this.presets = Model.Presets.Canonicalize(presets);
        RootSeed = rootSeed;
        BoardsPerPreset = boardsPerPreset;
        semanticId = Semantics.SemanticId.ForBoards(this.presets);
    }

    public UInt128 DrawRank(int presetIndex, int ordinal, UInt128 totalWorlds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(presetIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(presetIndex, presets.Length);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, BoardsPerPreset);
        return OrdinalRandom.DrawRank(RootSeed, presets[presetIndex].Id, ordinal, totalWorlds);
    }
}
