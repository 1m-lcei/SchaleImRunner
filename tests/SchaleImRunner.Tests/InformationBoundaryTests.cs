using SchaleImRunner.Execution;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class InformationBoundaryTests
{
    [Test]
    public async Task DifferentHiddenBoardsWithTheSameObservationsHaveTheSameNextChoice()
    {
        var preset = new Preset("hidden"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        var left = new GameController(preset, [new Placement(0, Cells.Rectangle(0, 1, 1, 2))]);
        var right = new GameController(preset, [new Placement(0, Cells.Rectangle(1, 2, 1, 2))]);
        foreach (int cell in Cells.Indices(Cells.All & ~Cells.Rectangle(0, 0, 2, 4)))
        {
            left.Open(cell);
            right.Open(cell);
        }
        left.Open(0);
        right.Open(0);
        foreach (var strategy in Enum.GetValues<StrategyId>())
        {
            var evaluator = new ReferencePolicyEvaluator(preset);
            var leftPlan = Policy.PrepareReference(
                left.State,
                PolicyMemory.Create(strategy, left.State.Generation)
            );
            var rightPlan = Policy.PrepareReference(
                right.State,
                PolicyMemory.Create(strategy, right.State.Generation)
            );
            var leftChoice = Policy.Finish(leftPlan, evaluator.Evaluate(leftPlan));
            var rightChoice = Policy.Finish(rightPlan, evaluator.Evaluate(rightPlan));
            await Assert.That(leftChoice.Cell).IsEqualTo(rightChoice.Cell);
            await Assert.That(leftChoice.G).IsEqualTo(rightChoice.G);
        }
    }
}
