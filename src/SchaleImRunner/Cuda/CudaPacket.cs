using System.Numerics;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Cuda;

public static class CudaPacket
{
    /// <summary>Bind fully computed exact rows. Null eligibility is for explicit exact diagnostics, never mixed-route substitution.</summary>
    public static ObservationBundle Bind(
        PublicState state,
        CudaGraph graph,
        CudaExactValues values,
        ulong expectedEpoch,
        ObservationEligibility? eligibility = null
    )
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(values);
        ValidateGraph(state, graph);
        if (
            eligibility is not null
            && (
                !eligibility.IsExact
                || eligibility.MemoNodes < 0
                || eligibility.PositiveNodes < 0
                || !ObservationKernel.IsExactBranch(
                    state.RemainingCount,
                    eligibility.Parent.Total,
                    eligibility.UsesWideLogicalCount,
                    eligibility.MemoNodes,
                    eligibility.PositiveNodes
                )
            )
        )
            throw new ArgumentException(
                "CUDA binding cannot replace an approximate observation request.",
                nameof(eligibility)
            );

        int count = graph.PlacementCount;
        if (
            values.Epoch != expectedEpoch
            || values.Flags != 0
            || values.Masses.Length != count
            || values.Hits.Length != Cells.Count
            || values.HitRows.Length != count * Cells.Count
            || values.MissRows.Length != Cells.Count * Cells.Count
        )
            Fail("CUDA packet epoch, flags or array lengths are invalid.");
        UInt128 total = values.Total;
        if (total == 0 || total > graph.Total || total > graph.MaxCertifiedInteger)
            Fail("CUDA posterior total is outside its certified graph bound.");

        int remainingArea = 0;
        for (int kind = 0; kind < 3; kind++)
            remainingArea +=
                state.Remaining[kind]
                * state.Preset.Kinds[kind].Height
                * state.Preset.Kinds[kind].Width;
        Span<UInt128> recomputedHits = stackalloc UInt128[Cells.Count];
        Span<UInt128> kindMasses = stackalloc UInt128[3];
        UInt128 massSum = 0;
        int positive = 0;
        ulong w = 0;
        for (int p = 0; p < count; p++)
        {
            UInt128 mass = values.Masses[p];
            int kind = graph.PlacementKinds[p];
            ulong mask = graph.PlacementMasks[p];
            bool enabled = state.Remaining[kind] > 0 && (mask & ~state.Unknown) == 0;
            if (mass > total || !enabled && mass != 0)
                Fail("CUDA placement mass is out of range or belongs to a disabled placement.");
            massSum += mass;
            kindMasses[kind] += mass;
            if (mass > 0)
            {
                positive++;
                w |= mask;
                ulong cells = mask;
                while (cells != 0)
                {
                    int cell = BitOperations.TrailingZeroCount(cells);
                    cells &= cells - 1;
                    recomputedHits[cell] += mass;
                }
            }
            UInt128 rowSum = 0;
            for (int cell = 0; cell < Cells.Count; cell++)
            {
                UInt128 joint = values.HitRows[p * Cells.Count + cell];
                if (joint > mass || (mask & (1UL << cell)) != 0 && joint != 0)
                    Fail(
                        "CUDA hit child mass is out of range or includes its recovered placement."
                    );
                rowSum += joint;
            }
            if (
                rowSum
                != (UInt128)(mass == 0 ? 0 : remainingArea - BitOperations.PopCount(mask)) * mass
            )
                Fail("CUDA hit child row has an invalid remaining-area sum.");
        }
        if (massSum != (UInt128)state.RemainingCount * total)
            Fail("CUDA placement masses do not sum to the remaining item count.");
        for (int kind = 0; kind < 3; kind++)
            if (kindMasses[kind] != (UInt128)state.Remaining[kind] * total)
                Fail("CUDA placement masses disagree with their typed counts.");
        UInt128 hitsSum = 0;
        for (int cell = 0; cell < Cells.Count; cell++)
        {
            UInt128 hit = values.Hits[cell];
            if (hit > total || hit != recomputedHits[cell])
                Fail("CUDA parent hits disagree with typed placement masses.");
            hitsSum += hit;
        }
        if (hitsSum != (UInt128)remainingArea * total || w == 0)
            Fail("CUDA parent hit sum or exact support is invalid.");

        // All 45 raw miss rows are computed, including unrequested cells. Only bundle presence denotes a requested child.
        for (int observation = 0; observation < Cells.Count; observation++)
        {
            UInt128 misses = total - values.Hits[observation],
                rowSum = 0;
            for (int cell = 0; cell < Cells.Count; cell++)
            {
                UInt128 removed = 0;
                for (int p = 0; p < count; p++)
                {
                    ulong mask = graph.PlacementMasks[p];
                    if ((mask & (1UL << observation)) != 0)
                        removed +=
                            (UInt128)values.HitRows[p * Cells.Count + cell]
                            + ((mask & (1UL << cell)) != 0 ? values.Masses[p] : 0UL);
                }
                UInt128 raw = values.MissRows[observation * Cells.Count + cell];
                if (
                    removed > values.Hits[cell]
                    || raw != (UInt128)values.Hits[cell] - removed
                    || raw > misses
                    || observation == cell && raw != 0
                )
                    Fail("CUDA miss child does not equal its exact observation partition.");
                rowSum += raw;
            }
            if (rowSum != (UInt128)remainingArea * misses)
                Fail("CUDA miss child row has an invalid remaining-area sum.");
        }

        var candidates = new CandidateMass[positive];
        var hits = new UInt128[Cells.Count];
        var hitChildren = new HitObservation[positive];
        int next = 0,
            missCount = 0;
        for (int cell = 0; cell < hits.Length; cell++)
        {
            hits[cell] = values.Hits[cell];
            if ((w & (1UL << cell)) != 0 && hits[cell] < total)
                missCount++;
        }
        for (int p = 0; p < count; p++)
        {
            if (values.Masses[p] == 0)
                continue;
            var placement = new Placement(graph.PlacementKinds[p], graph.PlacementMasks[p]);
            candidates[next] = new(placement, values.Masses[p]);
            var row = new UInt128[Cells.Count];
            for (int cell = 0; cell < row.Length; cell++)
                row[cell] = values.HitRows[p * Cells.Count + cell];
            hitChildren[next++] = new(placement, new(values.Masses[p], row, false));
        }
        var parent = new ExactAnalysis(total, candidates, hits, w, w);
        if (eligibility is not null)
            ValidateParent(parent, eligibility.Parent);
        var missChildren = new MissObservation[missCount];
        next = 0;
        for (int observation = 0; observation < Cells.Count; observation++)
        {
            if ((w & (1UL << observation)) == 0 || hits[observation] == total)
                continue;
            var row = new UInt128[Cells.Count];
            for (int cell = 0; cell < row.Length; cell++)
                row[cell] = values.MissRows[observation * Cells.Count + cell];
            missChildren[next++] = new(observation, new(total - hits[observation], row, false));
        }
        return new(
            state,
            parent,
            hitChildren,
            missChildren,
            eligibility?.MemoNodes ?? 0,
            eligibility?.PositiveNodes ?? 0,
            eligibility?.UsesWideLogicalCount ?? false
        );
    }

    private static void ValidateGraph(PublicState state, CudaGraph graph)
    {
        if (
            state.RemainingCount <= 1
            || graph.RootSpec
                != new CudaRootSpec(state.Remaining[0], state.Remaining[1], state.Remaining[2])
        )
            throw new ArgumentException(
                "CUDA graph root must match at least two remaining typed items.",
                nameof(graph)
            );
        if (
            !graph.IsDoubleExact
            || graph.Total == 0
            || graph.MaxCertifiedInteger < graph.Total
            || graph.PlacementCount > 3 * 2 * Cells.Count
            || graph.PlacementKinds.Length != graph.PlacementCount
        )
            throw new ArgumentException(
                "CUDA graph has no valid exact-integer certificate.",
                nameof(graph)
            );
        int index = 0;
        for (int kind = 0; kind < 3; kind++)
        {
            ItemKind shape = state.Preset.Kinds[kind];
            foreach (ulong mask in Cells.Placements(shape.Height, shape.Width))
            {
                if (
                    index >= graph.PlacementCount
                    || graph.PlacementKinds[index] != kind
                    || graph.PlacementMasks[index] != mask
                )
                    throw new ArgumentException(
                        "CUDA graph geometry or typed placement ordering differs from the state.",
                        nameof(graph)
                    );
                index++;
            }
        }
        if (index != graph.PlacementCount)
            throw new ArgumentException(
                "CUDA graph contains additional typed placements.",
                nameof(graph)
            );
    }

    private static void ValidateParent(ExactAnalysis actual, ExactAnalysis expected)
    {
        if (
            actual.Total != expected.Total
            || actual.W != expected.W
            || actual.G != expected.G
            || !actual.Hits.SequenceEqual(expected.Hits)
            || !actual.Candidates.SequenceEqual(expected.Candidates)
        )
            Fail("CUDA parent disagrees with the exact CPU eligibility packet.");
    }

    private static void Fail(string message) => throw new CudaExecutionException(message);
}
