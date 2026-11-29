using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Semantics;

namespace SchaleImRunner.Tests;

public class PolicyEvaluatorTests
{
    [Test]
    public async Task EveryStrategyMatchesReferenceAcrossTinyWorldsOnOneSharedWorker()
    {
        foreach (int count in new[] { 2, 4 })
        {
            var preset = new Preset("cpu-tiny"u8, new(1, 2, count), new(1, 3, 0), new(2, 2, 0));
            var root = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 4));
            var broker = Broker();
            try
            {
                var cpu = new PolicyEvaluator(preset, broker);
                var reference = new ReferencePolicyEvaluator(preset);
                foreach (var world in Worlds(count))
                foreach (StrategyId strategy in Enum.GetValues<StrategyId>())
                {
                    var state = root;
                    var memory = PolicyMemory.Create(strategy, state.Generation);
                    while (!state.IsComplete)
                    {
                        var plan = Policy.Prepare(state, memory);
                        var proposal = Policy.Finish(
                            plan,
                            await cpu.EvaluateAsync(plan).WaitAsync(TimeSpan.FromSeconds(10))
                        );
                        var expectedPlan = Policy.PrepareReference(state, memory);
                        var expected = Policy.Finish(
                            expectedPlan,
                            reference.Evaluate(expectedPlan)
                        );
                        Check(
                            proposal.Cell == expected.Cell && proposal.G == expected.G,
                            "CPU choice differs from exact tiny reference."
                        );
                        if (proposal.Draft is L15PolicyMemory retained)
                            Check(
                                expected.Draft is L15PolicyMemory expectedRetained
                                    && retained.Order.SequenceEqual(expectedRetained.Order)
                                    && retained.Cursor == expectedRetained.Cursor,
                                "Retained plan differs from reference."
                            );
                        Placement? hit = null;
                        foreach (Placement item in world)
                            if ((item.Mask & (1UL << proposal.Cell)) != 0)
                                hit = item;
                        var observation = new Observation(state, proposal.Cell, hit);
                        memory = Policy.Apply(memory, proposal, observation);
                        state = observation.After;
                    }
                }
                Check(
                    broker.Scheduler.Snapshot.PeakWorkers == 1,
                    "Policy work escaped its shared single worker."
                );
            }
            finally
            {
                await broker.DisposeAsync();
            }
            Check(
                broker.Snapshot.LivePacketBytes == 0 && broker.Snapshot.ActiveReservedBytes == 0,
                "CPU policy retained broker resources."
            );
        }
    }

    [Test]
    public async Task RetainedL15ProfileAndGenerationGuardsSurviveAsyncEvaluation()
    {
        var preset = new Preset("cpu-retained"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
        var state = new PublicState(preset, Cells.All & ~Cells.Rectangle(0, 0, 2, 4));
        await using var broker = Broker();
        var evaluator = new PolicyEvaluator(preset, broker);
        var memory = PolicyMemory.Create(StrategyId.L15, state.Generation);
        var plan = Policy.Prepare(state, memory);
        var evaluation = await evaluator.EvaluateAsync(plan).WaitAsync(TimeSpan.FromSeconds(10));
        var proposal = Policy.Finish(plan, evaluation);
        var miss = new Observation(state, proposal.Cell, null);
        memory = Policy.Apply(memory, proposal, miss);
        var nextPlan = Policy.Prepare(miss.After, memory);
        var next = Policy.Finish(nextPlan, await evaluator.EvaluateAsync(nextPlan));
        Check(
            ((L15PolicyMemory)next.Draft).Order.SequenceEqual(
                ((L15PolicyMemory)proposal.Draft).Order
            )
                && ((L15PolicyMemory)next.Draft).Cursor > ((L15PolicyMemory)proposal.Draft).Cursor,
            "CPU L15 replanned after a miss."
        );
        await Assert
            .That(async () =>
                await evaluator.EvaluateAsync(Policy.PrepareReference(state, plan.Memory))
            )
            .Throws<InvalidOperationException>();
        await Assert
            .That(() => new ReferencePolicyEvaluator(preset).Evaluate(plan))
            .Throws<InvalidOperationException>();
        await Assert
            .That(() => Policy.Finish(nextPlan, evaluation))
            .Throws<InvalidOperationException>();
        await Assert.That(() => Policy.Prepare(state, memory)).Throws<InvalidOperationException>();
        await Assert
            .That(async () => await evaluator.EvaluateAsync(plan, new CancellationToken(true)))
            .Throws<OperationCanceledException>();
        Check(
            !SemanticId
                .ForRuntime([preset], [StrategyId.L15])
                .SequenceEqual(SemanticId.ForReference([preset], [StrategyId.L15])),
            "CPU and reference semantics were conflated."
        );
    }

    [Test]
    public async Task PresetIdentityUsesItsDefinitionRatherThanItsObjectReference()
    {
        var preset = new Preset("cpu-identity"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
        var equivalent = new Preset(preset.Id, preset.Kinds);
        var different = new Preset(preset.Id, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        await using var broker = Broker();
        var evaluator = new PolicyEvaluator(preset, broker);
        var opened = Cells.All & ~Cells.Rectangle(0, 0, 2, 4);
        var state = new PublicState(preset, opened);
        var equivalentState = new PublicState(equivalent, opened);
        var first = await evaluator.EvaluateAsync(
            Policy.Prepare(state, PolicyMemory.Create(StrategyId.P01, state.Generation))
        );
        var second = await evaluator.EvaluateAsync(
            Policy.Prepare(
                equivalentState,
                PolicyMemory.Create(StrategyId.P01, equivalentState.Generation)
            )
        );
        Check(
            first.Cell == second.Cell && first.G == second.G,
            "Equivalent preset objects changed CPU policy output."
        );
        var differentState = new PublicState(different, opened);
        await Assert
            .That(async () =>
                await evaluator.EvaluateAsync(
                    Policy.Prepare(
                        differentState,
                        PolicyMemory.Create(StrategyId.P01, differentState.Generation)
                    )
                )
            )
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task OneRunScopeSharesItsEightWorkerPoolAcrossDistinctPresets()
    {
        var factory = new PolicyEvaluatorFactory(
            new ObservationBrokerFactory(
                new ObservationKernel(),
                NullLogger<ObservationBroker>.Instance,
                TimeProvider.System
            )
        );
        var scope = factory.Create(new() { Workers = 8 });
        try
        {
            var first = new Preset("scope-a"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
            var second = new Preset("scope-b"u8, new(1, 2, 1), new(1, 3, 1), new(2, 2, 0));
            var evaluators = new[] { scope.ForPreset(first), scope.ForPreset(second) };
            var presets = new[] { first, second };
            var selections = new Task<PolicyEvaluation>[16];
            for (int i = 0; i < selections.Length; i++)
            {
                var state = new PublicState(
                    presets[i % 2],
                    Cells.All & ~Cells.Rectangle(0, 0, 2, 4)
                );
                var plan = Policy.Prepare(
                    state,
                    PolicyMemory.Create(StrategyId.L08, state.Generation)
                );
                selections[i] = evaluators[i % 2].EvaluateAsync(plan);
            }
            var results = await Task.WhenAll(selections).WaitAsync(TimeSpan.FromSeconds(10));
            Check(
                results.All(result => (result.G & (1UL << result.Cell)) != 0),
                "Shared-scope selection was illegal."
            );
            Check(
                scope.Broker.Scheduler.WorkerCount == 8
                    && scope.Broker.Scheduler.Snapshot.PeakWorkers is > 0 and <= 8,
                "Preset evaluators did not use the run's single bounded CPU pool."
            );
            Check(
                scope.Broker.Snapshot.Executions == 2,
                "Equivalent concurrent preset requests were not shared by the run broker."
            );
        }
        finally
        {
            await scope.DisposeAsync();
        }
        Check(
            scope.Broker.Snapshot.LivePacketBytes == 0
                && scope.Broker.Scheduler.Snapshot.ActiveWorkers == 0,
            "Run scope disposal left worker or packet resources alive."
        );
    }

    private static ObservationBroker Broker() =>
        new(
            new ObservationKernel(),
            NullLogger<ObservationBroker>.Instance,
            TimeProvider.System,
            new()
            {
                Workers = 1,
                MaxSubscribers = 1,
                CacheBytes = 0,
            }
        );

    private static List<Placement[]> Worlds(int count)
    {
        var placements = new List<Placement>();
        for (int row = 0; row < 2; row++)
        for (int column = 0; column < 4; column++)
        {
            if (column < 3)
                placements.Add(
                    new(0, (1UL << (row * 9 + column)) | (1UL << (row * 9 + column + 1)))
                );
            if (row == 0)
                placements.Add(new(0, (1UL << column) | (1UL << (9 + column))));
        }
        var worlds = new List<Placement[]>();
        Add(0, [], 0);
        return worlds;
        void Add(int first, List<Placement> selected, ulong occupied)
        {
            if (selected.Count == count)
            {
                worlds.Add(selected.ToArray());
                return;
            }
            for (int i = first; i < placements.Count; i++)
            {
                Placement item = placements[i];
                if ((item.Mask & occupied) != 0)
                    continue;
                selected.Add(item);
                Add(i + 1, selected, occupied | item.Mask);
                selected.RemoveAt(selected.Count - 1);
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
