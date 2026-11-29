using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Policies;

public sealed partial class ReferencePolicyEvaluator
{
    private sealed partial class EvaluationContext
    {
        public int GridHit(Preset preset, ExactAnalysis analysis)
        {
            int best = -1;
            UInt128 maximum = 0;
            foreach (int cell in Cells.Indices(GridFor(preset) & analysis.W))
            {
                token.ThrowIfCancellationRequested();
                UInt128 hits = 0;
                foreach (CandidateMass candidate in analysis.Candidates)
                    if ((candidate.Placement.Mask & (1UL << cell)) != 0)
                        hits = checked(hits + candidate.Mass);
                if (best < 0 || hits > maximum)
                    (best, maximum) = (cell, hits);
            }
            return best >= 0 ? best : ThrowHelper.ThrowIfInvalidOperation<int>("No grid anchor.");
        }

        public int GridRollout(Preset preset, PublicState state, ExactAnalysis analysis)
        {
            int best = -1;
            UInt128 bestCost = 0;
            foreach (int anchor in Cells.Indices(GridFor(preset) & analysis.W))
            {
                token.ThrowIfCancellationRequested();
                int cell = SelectGrid(preset, analysis, anchor);
                UInt128 misses = checked(analysis.Total - analysis.Hits[cell]);
                UInt128 cost = misses;
                if (misses > 0)
                    cost = checked(cost + GridContinuation(preset, state.Observe(cell, null)));
                if (best < 0 || cost < bestCost)
                    (best, bestCost) = (cell, cost);
            }
            return best >= 0 ? best : ThrowHelper.ThrowIfInvalidOperation<int>("No grid anchor.");
        }

        private UInt128 GridContinuation(Preset preset, PublicState state)
        {
            token.ThrowIfCancellationRequested();
            ExactAnalysis analysis = Analyze(state);
            int cell = SelectGrid(preset, analysis);
            UInt128 misses = checked(analysis.Total - analysis.Hits[cell]);
            return misses == 0
                ? 0
                : checked(misses + GridContinuation(preset, state.Observe(cell, null)));
        }
    }
}
