using Microsoft.Extensions.Logging;

namespace SchaleImRunner.Storage;

public sealed class EventJournalFactory
{
    private readonly ILogger<EventJournal> logger;
    private readonly TimeProvider clock;
    internal Action<JournalWriteStage>? Fault { get; init; }

    public EventJournalFactory(ILogger<EventJournal> logger, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.logger = logger;
        clock = timeProvider;
    }

    public EventJournal Create(string path, ReadOnlySpan<byte> identity) =>
        new(path, identity, false, logger, clock, Fault);

    public EventJournal Resume(string path, ReadOnlySpan<byte> identity) =>
        new(path, identity, true, logger, clock, Fault);
}
