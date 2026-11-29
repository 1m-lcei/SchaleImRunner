using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Tests;

public class L06LifecycleTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SearchTransitionsDependOnStageAndRecoveryNeverAdvances(bool second)
    {
        var preset = new Preset("l06-cycle"u8, new(1, 2, 3), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        var memory = new L06PolicyMemory(secondDiscovery: second);
        var item = new Placement(0, Cells.Rectangle(0, 0, 1, 2));
        var hit = Apply(state, memory, 0, item);
        await Assert.That(((L06PolicyMemory)hit).SecondDiscovery).IsEqualTo(!second);
        await Assert
            .That(((L06PolicyMemory)Apply(state, memory, 0, null)).SecondDiscovery)
            .IsFalse();
        var discovered = state.Observe(0, item);
        var recoveryMemory = memory with { Generation = discovered.Generation };
        var recovered = Apply(discovered, recoveryMemory, 1, item);
        await Assert.That(((L06PolicyMemory)recovered).SecondDiscovery).IsEqualTo(second);
        await Assert.That(recovered.Generation).IsEqualTo(discovered.Generation + 1);
        await Assert.That(recovered.BoundState!.ValueEquals(discovered.Observe(1, item))).IsTrue();
    }

    [Test]
    public async Task Ps10ReturnsToFirstStageAfterItsSecondSearchMiss()
    {
        var preset = Presets.All.Single(p => p.Id.SequenceEqual("PS10"u8));
        var item = new Placement(0, 481977696256UL);
        var state = new PublicState(preset, item.Mask, [item]);
        PolicyMemory memory = new L06PolicyMemory(state.Generation, secondDiscovery: true);
        memory = Apply(state, memory, 12, null);
        state = state.Observe(12, null);
        await Assert.That(((L06PolicyMemory)memory).SecondDiscovery).IsFalse();
        using var arena = new WorkerArena();
        var bundle = new ObservationKernel().Evaluate(state, arena);
        var plan = Policy.PrepareObservation(state, memory);
        var proposal = Policy.Finish(plan, ObservationPolicyEvaluator.Evaluate(plan, bundle));
        await Assert.That(proposal.Cell).IsEqualTo(41);
        await Assert.That(proposal.G).IsEqualTo(34702394388479UL);
    }

    private static PolicyMemory Apply(
        PublicState state,
        PolicyMemory memory,
        int cell,
        Placement? item
    )
    {
        var plan = Policy.PrepareReference(state, memory);
        var proposal = Policy.Finish(plan, new PolicyEvaluation(plan, cell, 1UL << cell));
        return Policy.Apply(memory, proposal, new Observation(state, cell, item));
    }
}
