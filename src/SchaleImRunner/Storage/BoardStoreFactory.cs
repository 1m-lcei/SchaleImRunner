using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;

namespace SchaleImRunner.Storage;

public sealed class BoardStoreFactory
{
    private readonly ILogger<BoardStore> logger;
    private readonly TimeProvider timeProvider;
    internal Action<BoardWriteStage>? Fault { get; init; }

    public BoardStoreFactory(ILogger<BoardStore> logger, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.logger = logger;
        this.timeProvider = timeProvider;
    }

    public BoardStore Create(string path, BoardPlan plan, ImmutableArray<CompiledSampler> samplers) =>
        BoardStore.Create(path, plan, samplers, logger, timeProvider, Fault);

    public BoardStore Resume(string path, BoardPlan plan, ImmutableArray<CompiledSampler> samplers) =>
        BoardStore.Resume(path, plan, samplers, logger, timeProvider, Fault);
}
