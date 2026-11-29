using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class PolicyEvaluatorSharingTests
{
    [Test]
    public async Task OneEvaluatorMatchesIndependentEvaluatorsAcrossConcurrentMixedStates()
    {
        var factory = new PolicyEvaluatorFactory(
            new ObservationBrokerFactory(
                new ObservationKernel(),
                NullLogger<ObservationBroker>.Instance,
                TimeProvider.System
            )
        );
        await using var scope = factory.Create(
            new()
            {
                Workers = 4,
                MaxSubscribers = 32,
                CacheBytes = 0,
            }
        );
        var preset = new Preset("shared-evaluator"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
        ulong opened = Cells.All & ~Cells.Rectangle(0, 0, 2, 4);
        StrategyId[] strategies =
        [
            StrategyId.P01,
            StrategyId.C06,
            StrategyId.L06,
            StrategyId.L08,
            StrategyId.L15,
            StrategyId.H11,
        ];
        var plans = new PolicyPlan[strategies.Length];
        for (int i = 0; i < plans.Length; i++)
        {
            var state = new PublicState(preset, opened | Cells.Bit(20 + i));
            plans[i] = Policy.Prepare(state, PolicyMemory.Create(strategies[i], state.Generation));
        }

        var independent = new PolicyEvaluation[plans.Length];
        for (int i = 0; i < plans.Length; i++)
            independent[i] = await new PolicyEvaluator(preset, scope.Broker)
                .EvaluateAsync(plans[i])
                .WaitAsync(TimeSpan.FromSeconds(20));

        var shared = scope.ForPreset(preset);
        PolicyEvaluation[] concurrent = await Task.WhenAll(
                plans.Select(plan => shared.EvaluateAsync(plan))
            )
            .WaitAsync(TimeSpan.FromSeconds(30));
        for (int i = 0; i < concurrent.Length; i++)
        {
            Check(
                concurrent[i].Cell == independent[i].Cell && concurrent[i].G == independent[i].G,
                $"Sharing changed {strategies[i]} selection at mixed state {i}."
            );
            Check(
                (concurrent[i].G & Cells.Bit(concurrent[i].Cell)) != 0,
                $"Shared evaluator returned an illegal {strategies[i]} selection at state {i}."
            );
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
