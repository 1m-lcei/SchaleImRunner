namespace SchaleImRunner.Execution;

public sealed record GameResult(
    GameKey Key,
    int Calls,
    int Misses,
    bool Terminal,
    bool B2Reached,
    int? M2,
    int? W2Star,
    byte[] TraceHash
);

public sealed record GameAttempt(
    GameKey Key,
    Guid Segment,
    bool Completed,
    RunStopReason Reason,
    double? PreparationSeconds,
    double? PlaySeconds
);

public sealed record RunSegmentTiming(
    Guid Segment,
    bool Resumed,
    double PreparationSeconds,
    double InitialReplaySeconds,
    double PlaySeconds,
    double CleanupSeconds,
    RunStopReason Reason
);

public sealed record RunReportData(
    byte[] PlanIdentity,
    GameResult[] Games,
    GameAttempt[] Attempts,
    RunSegmentTiming[] Segments,
    long HistoricalFailures
)
{
    public static RunReportData FromReplay(ReplaySnapshot snapshot) =>
        new(
            snapshot.PlanIdentity.ToArray(),
            snapshot
                .Games.Values.Select(g => new GameResult(
                    g.Key,
                    g.Calls,
                    g.Misses,
                    g.Terminal,
                    g.B2Reached,
                    g.M2,
                    g.W2Star,
                    g.TraceHash.ToArray()
                ))
                .ToArray(),
            snapshot.Attempts.ToArray(),
            [],
            snapshot.FailureCount
        );
}
