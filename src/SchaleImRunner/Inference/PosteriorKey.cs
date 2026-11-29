using SchaleImRunner.Model;

namespace SchaleImRunner.Inference;

// The broker serves only mixed-fma-v1 ObservationBundles; policy history is not a numeric key.
internal readonly record struct PosteriorKey(
    ulong UnknownAndRemaining,
    int H0,
    int W0,
    int H1,
    int W1,
    int H2,
    int W2
)
{
    internal static PosteriorKey From(PublicState state)
    {
        var kinds = state.Preset.Kinds;
        var remaining = state.Remaining;
        // Unknown occupies 45 bits; each remaining count is at most 45 and fits six more bits.
        return new(
            state.Unknown
                | (ulong)remaining[0] << Cells.Count
                | (ulong)remaining[1] << (Cells.Count + 6)
                | (ulong)remaining[2] << (Cells.Count + 12),
            kinds[0].Height,
            kinds[0].Width,
            kinds[1].Height,
            kinds[1].Width,
            kinds[2].Height,
            kinds[2].Width
        );
    }
}
