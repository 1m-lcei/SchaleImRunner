using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class ContinuationSchedulingTests
{
    [Test]
    public async Task TerminalChildrenDoNotScheduleEveryEmptyRank()
    {
        foreach (int workers in new[] { 1, 8 })
        {
            var preset = new Preset(
                "terminal-continuation"u8,
                new(1, 2, 1),
                new(1, 1, 0),
                new(1, 1, 0)
            );
            var state = new PublicState(preset, Cells.All & ~3UL);
            await using var scheduler = new CpuScheduler(workers, queueCapacity: 1);
            var parent = await scheduler.RunAsync(
                (arena, token) => ExactKernel.Analyze(state, arena, token)
            );
            long before = scheduler.Snapshot.CompletedSlices;
            var result = await new ContinuationSolver(scheduler).SolveAsync(
                state,
                parent,
                new[] { 0, 1 }
            );
            long submitted = scheduler.Snapshot.CompletedSlices - before;
            // Allow the parent/result completion counter race while rejecting 90 empty rank jobs.
            if (submitted > 6)
                throw new InvalidOperationException($"Empty ranks scheduled {submitted} slices.");
            if (
                result.NodeCount != 0
                || result.EdgeCount != 2
                || result.Choices.Length != 2
                || result.Choices.ToArray().Any(choice => choice.Cost != 0)
            )
                throw new InvalidOperationException("Terminal continuation graph changed.");
        }
    }
}
