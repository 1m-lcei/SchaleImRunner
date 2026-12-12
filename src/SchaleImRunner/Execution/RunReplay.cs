using System.Numerics;
using System.Security.Cryptography;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Execution;

public sealed class ReplayedGame
{
    internal ReplayedGame(GameKey key, GameController controller, PolicyMemory memory) =>
        (Key, this.controller, this.memory) = (key, controller, memory);

    public GameKey Key { get; }
    private GameController? controller;
    private PolicyMemory? memory;
    private int finalCalls,
        finalMisses;
    public GameController Controller =>
        controller ?? throw new InvalidOperationException("Completed runner state released.");
    public PolicyMemory Memory
    {
        get => memory ?? throw new InvalidOperationException("Completed runner state released.");
        internal set => memory = value;
    }
    public int Calls => controller?.State.Generation ?? finalCalls;
    public int Misses => controller?.State.EmptyOpens ?? finalMisses;

    // Coordinator-only snapshots retain the metrics and trace. Public replay keeps navigable states.
    internal void CompactTerminal()
    {
        if (!Terminal)
            throw new InvalidOperationException("Cannot release a live game.");
        finalCalls = Calls;
        finalMisses = Misses;
        controller = null;
        memory = null;
    }

    public bool Terminal { get; internal set; }
    internal byte[] Trace { get; set; } = new byte[32];
    public ReadOnlySpan<byte> TraceHash => Trace;
    public bool B2Reached { get; internal set; }
    public int? M2 { get; internal set; }
    public int? W2Star { get; internal set; }
    internal int B2StartMisses { get; set; }
}

public sealed class ReplaySnapshot
{
    private readonly ReadOnlyMemory<byte> planIdentity;

    internal ReplaySnapshot(
        Dictionary<GameKey, ReplayedGame> games,
        long committedEventCount,
        long failures,
        long stoppedSegments,
        RunStopReason lastStopReason,
        ReadOnlyMemory<byte> planIdentity
    ) =>
        (
            MutableGames,
            CommittedEventCount,
            FailureCount,
            StoppedSegmentCount,
            LastStopReason,
            this.planIdentity
        ) = (games, committedEventCount, failures, stoppedSegments, lastStopReason, planIdentity);

    public ReadOnlySpan<byte> PlanIdentity => planIdentity.Span;

    public IReadOnlyDictionary<GameKey, ReplayedGame> Games => MutableGames;
    internal Dictionary<GameKey, ReplayedGame> MutableGames { get; }
    public long CommittedEventCount { get; }
    public long FailureCount { get; }
    public long StoppedSegmentCount { get; }
    public RunStopReason LastStopReason { get; }
    public IReadOnlyList<GameAttempt> Attempts { get; internal init; } = [];
    internal bool EndsWithStop { get; init; }
}

public static class RunReplay
{
    public static Task<ReplaySnapshot> ReplayAsync(
        RunPlan plan,
        BoardStore boards,
        EventJournal journal,
        PolicyEvaluationScope policies,
        bool verifySelections = false,
        CancellationToken cancellationToken = default
    ) =>
        ReplayAsync(
            plan,
            boards,
            journal,
            policies,
            verifySelections,
            null,
            cancellationToken,
            compact: false
        );

    internal static async Task<ReplaySnapshot> ReplayAsync(
        RunPlan plan,
        BoardStore boards,
        EventJournal journal,
        PolicyEvaluationScope policies,
        bool verifySelections,
        SavedRunResults? saved,
        CancellationToken cancellationToken,
        bool compact = true
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(boards);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(policies);
        cancellationToken.ThrowIfCancellationRequested();
        if (boards.Count != checked(plan.Presets.Length * plan.BoardsPerPreset))
            throw new InvalidDataException("Replay requires the complete planned board store.");
        var games = new Dictionary<GameKey, ReplayedGame>();
        var reader = new PlannedBoardReader(boards, plan.BoardsPerPreset);
        var attempts = new Dictionary<(GameKey, Guid), GameAttempt>();
        var evaluators = new PolicyEvaluator[plan.Presets.Length];
        for (int i = 0; i < evaluators.Length; i++)
            evaluators[i] = new PolicyEvaluator(plan.Presets[i], policies.Broker);
        var segments = new Dictionary<Guid, RunStopReason?>();
        var active = new HashSet<GameKey>();
        RunStopReason? failure = null;
        Guid segment = Guid.Empty;
        bool stopped = false;
        long records = 0,
            failures = 0,
            stoppedSegments = 0;
        RunStopReason lastStop = RunStopReason.None;
        var recordsToReplay = journal.ReadCommittedMemory(
            saved is null ? null : (saved.CommittedEventCount, saved.JournalCommitHash)
        );
        foreach (ReadOnlyMemory<byte> bytes in recordsToReplay)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (records == saved?.CommittedEventCount)
                ValidateSavedPrefix(saved.Data);
            RunEvent value = RunEvents.Decode(bytes.Span);
            if (value.Segment != segment)
            {
                if (!segments.TryAdd(value.Segment, null))
                    throw new InvalidDataException("A closed segment reappeared in the journal.");
                segment = value.Segment;
                stopped = false;
                active.Clear();
                failure = null;
            }
            if (stopped)
                throw new InvalidDataException("A stopped segment contains additional events.");
            if (
                failure is { } cause
                && (value.Kind != RunEventKind.SegmentStopped || value.Reason != cause)
            )
                throw new InvalidDataException(
                    "Game failure must end its segment with the same reason."
                );
            records++;
            if (value.Kind == RunEventKind.SegmentStopped)
            {
                if (value.Status == RunStatus.Succeeded && !AllTerminal(games, plan.PlannedGames))
                    throw new InvalidDataException(
                        "A successful segment stopped before all planned games were terminal."
                    );
                stopped = true;
                stoppedSegments++;
                lastStop = value.Reason;
                segments[segment] = value.Reason;
                var interrupted =
                    RunEvents.StatusFor(value.Reason) == RunStatus.Failed
                        ? RunStopReason.Cancelled
                        : value.Reason;
                foreach (var key in active)
                    attempts[(key, segment)] = attempts[(key, segment)] with
                    {
                        Reason = interrupted,
                    };
                continue;
            }
            ValidateKey(plan, value.Key);
            var attemptKey = (value.Key, segment);
            bool firstInAttempt = !attempts.ContainsKey(attemptKey);
            if (
                firstInAttempt
                != (value.Kind is RunEventKind.GameStarted or RunEventKind.GameResumed)
            )
                throw new InvalidDataException(
                    "Each game attempt must start or resume exactly once in its segment."
                );
            if (firstInAttempt)
            {
                active.Add(value.Key);
                attempts.Add(
                    attemptKey,
                    new(value.Key, segment, false, RunStopReason.Interrupted, null, null)
                );
            }
            try
            {
                if (value.Kind == RunEventKind.GameStarted)
                {
                    if (games.ContainsKey(value.Key))
                        throw new InvalidDataException("A game was started more than once.");
                    StoredBoard board = reader.Read(value.Key);
                    if (
                        board.PresetIndex != value.Key.PresetIndex
                        || board.Ordinal != value.Key.Ordinal
                    )
                        throw new InvalidDataException(
                            "Board store ordinal differs from the planned game."
                        );
                    var controller = new GameController(
                        plan.Presets[value.Key.PresetIndex],
                        board.Placements
                    );
                    var memory = PolicyMemory.Create(value.Key.Strategy);
                    var game = new ReplayedGame(value.Key, controller, memory);
                    ValidateSnapshot(value, game);
                    RunEvents.ExtendTrace(game.Trace, value, game.Trace);
                    games.Add(value.Key, game);
                    continue;
                }
                if (!games.TryGetValue(value.Key, out ReplayedGame? current))
                    throw new InvalidDataException("A game event preceded its start.");
                if (current.Terminal)
                    throw new InvalidDataException("A terminal game contains additional events.");
                if (value.Kind == RunEventKind.GameResumed)
                {
                    ValidateSnapshot(value, current);
                    continue;
                }
                if (value.Kind == RunEventKind.GameFailure)
                {
                    ValidateSnapshot(value, current);
                    failures++;
                    failure = value.Reason;
                    active.Remove(value.Key);
                    attempts[attemptKey] = attempts[attemptKey] with { Reason = value.Reason };
                    continue;
                }
                if (value.Kind == RunEventKind.GameTerminal)
                {
                    ValidateSnapshot(value, current);
                    PublicState state = current.Controller.State;
                    if (!state.IsComplete || current.Calls != state.Preset.Area + current.Misses)
                        throw new InvalidDataException(
                            "Terminal recovery or cost invariant failed."
                        );
                    current.Terminal = true;
                    active.Remove(value.Key);
                    if (compact)
                        current.CompactTerminal();
                    else
                        current.Controller.ReleaseCompletedBoard();
                    attempts[attemptKey] = attempts[attemptKey] with
                    {
                        Completed = true,
                        Reason = RunStopReason.None,
                    };
                    RunEvents.ExtendTrace(current.Trace, value, current.Trace);
                    continue;
                }
                if (value.Kind != RunEventKind.CellOpened)
                    throw new InvalidDataException("Unknown game event.");
                PublicState before = current.Controller.State;
                if (
                    value.Generation != before.Generation + 1
                    || before.IsComplete
                    || (value.G & ~before.Unknown) != 0
                )
                    throw new InvalidDataException(
                        "Opening generation or candidate set is invalid."
                    );
                bool recovery = (before.KnownUnopened & Cells.Bit(value.Cell)) != 0;
                if (recovery != value.IsRecovery)
                    throw new InvalidDataException(
                        "Recorded recovery flag differs from public state."
                    );
                PolicyPlan request = Policy.Prepare(before, current.Memory);
                PolicyEvaluation evaluation;
                bool verify =
                    verifySelections
                    || value.Key.Strategy == StrategyId.L15
                        && before.RemainingCount == 2
                        && before.KnownUnopened == 0;
                if (verify)
                {
                    evaluation = await evaluators[value.Key.PresetIndex]
                        .EvaluateAsync(request, cancellationToken)
                        .ConfigureAwait(false);
                    if (
                        evaluation.Cell != value.Cell
                        || evaluation.G != value.G
                        || !RunEvents.MatchesRetainedPlan(
                            evaluation.Draft,
                            value.DraftOrder,
                            value.DraftCursor
                        )
                    )
                        throw new InvalidDataException(
                            "Recorded policy selection or retained plan differs from its evaluation."
                        );
                }
                else
                {
                    if (
                        !RunEvents.MatchesRetainedPlan(
                            current.Memory,
                            value.DraftOrder,
                            value.DraftCursor
                        )
                    )
                        throw new InvalidDataException(
                            "Recorded policy draft changes a retained plan outside its planning phase."
                        );
                    evaluation = new(request, value.Cell, value.G);
                }
                PolicyProposal proposal = Policy.Finish(request, evaluation);
                CaptureB2(current);
                Observation observation = current.Controller.Open(value.Cell);
                if (observation.Item != value.Revealed)
                    throw new InvalidDataException(
                        "Recorded observation differs from the hidden board."
                    );
                current.Memory = Policy.Apply(current.Memory, proposal, observation);
                if (observation.IsDiscovery && before.RemainingCount == 1 && current.B2Reached)
                    current.M2 = current.Misses - current.B2StartMisses;
                ValidateSnapshot(value, current);
                RunEvents.ExtendTrace(current.Trace, value, current.Trace);
            }
            catch (Exception exception)
                when (exception is ArgumentException or InvalidOperationException)
            {
                throw new InvalidDataException(
                    "Committed game event violates the game or policy invariant.",
                    exception
                );
            }
        }
        if (records == saved?.CommittedEventCount)
            ValidateSavedPrefix(saved.Data);
        return new(games, records, failures, stoppedSegments, lastStop, plan.IdentityMemory)
        {
            EndsWithStop = stopped,
            Attempts = attempts.Values.ToArray(),
        };

        void ValidateSavedPrefix(RunReportData data)
        {
            if (
                data.Games.Length != games.Count
                || data.Attempts.Length != attempts.Count
                || data.HistoricalFailures != failures
                || (stopped ? saved!.Reason != lastStop : saved!.Status != RunStatus.Succeeded)
                || data.Segments.Any(s =>
                    !segments.TryGetValue(s.Segment, out var reason) || reason != s.Reason
                )
            )
                throw new InvalidDataException(
                    "Saved result counts or segments differ from the committed prefix."
                );
            foreach (var attempt in data.Attempts)
                if (
                    !attempts.TryGetValue((attempt.Key, attempt.Segment), out var recorded)
                    || attempt.Completed != recorded.Completed
                    || attempt.Reason != recorded.Reason
                )
                    throw new InvalidDataException(
                        "Saved attempt differs from the committed prefix."
                    );
            foreach (var result in data.Games)
                if (
                    !games.TryGetValue(result.Key, out var game)
                    || result.Calls != game.Calls
                    || result.Misses != game.Misses
                    || result.Terminal != game.Terminal
                    || result.B2Reached != game.B2Reached
                    || result.M2 != game.M2
                    || result.W2Star != game.W2Star
                    || !result.TraceHash.AsSpan().SequenceEqual(game.TraceHash)
                )
                    throw new InvalidDataException(
                        "Saved per-board measurements differ from replay."
                    );
        }
    }

    private static bool AllTerminal(Dictionary<GameKey, ReplayedGame> games, int planned)
    {
        if (games.Count != planned)
            return false;
        foreach (ReplayedGame game in games.Values)
            if (!game.Terminal)
                return false;
        return true;
    }

    private static void ValidateKey(RunPlan plan, GameKey key)
    {
        bool strategy = false;
        foreach (StrategyId item in plan.Strategies)
            if (item == key.Strategy)
                strategy = true;
        if (
            (uint)key.PresetIndex >= plan.Presets.Length
            || (uint)key.Ordinal >= plan.BoardsPerPreset
            || !strategy
        )
            throw new InvalidDataException("Journal game key is outside the run plan.");
    }

    private static void ValidateSnapshot(RunEvent value, ReplayedGame game)
    {
        PublicState state = game.Controller.State;
        Span<byte> stateHash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> memoryHash = stackalloc byte[SHA256.HashSizeInBytes];
        RunEvents.HashState(state, stateHash);
        RunEvents.HashMemory(
            game.Memory,
            memoryHash,
            ReferenceEquals(state, game.Memory.BoundState) ? stateHash : default
        );
        if (
            value.Generation != state.Generation
            || value.Calls != game.Calls
            || value.Misses != game.Misses
            || game.Calls != BitOperations.PopCount(state.Opened)
            || game.Calls != BitOperations.PopCount(state.Opened & state.Revealed) + game.Misses
            || !value.StateHash.SequenceEqual(stateHash)
            || !value.MemoryHash.SequenceEqual(memoryHash)
        )
            throw new InvalidDataException(
                "Recorded state, memory or consumption hash differs from replay."
            );
    }

    internal static void CaptureB2(ReplayedGame game)
    {
        PublicState state = game.Controller.State;
        if (game.B2Reached || state.KnownUnopened != 0 || state.RemainingCount != 1)
            return;
        int area = 0;
        for (int kind = 0; kind < 3; kind++)
            if (state.Remaining[kind] != 0)
                area = state.Preset.Kinds[kind].Height * state.Preset.Kinds[kind].Width;
        if (area != 2)
            return;
        game.B2Reached = true;
        game.B2StartMisses = game.Misses;
        game.W2Star = MaximumDominoMatching(state.Unknown) + 1;
    }

    private static int MaximumDominoMatching(ulong unknown)
    {
        Span<int> matches = stackalloc int[Cells.Count];
        for (int i = 0; i < matches.Length; i++)
            matches[i] = -1;
        int count = 0;
        foreach (int cell in Cells.Indices(unknown))
        {
            if ((cell / Cells.Columns + cell % Cells.Columns) % 2 != 0)
                continue;
            ulong visited = 0;
            if (Augment(cell, unknown, matches, ref visited))
                count++;
        }
        return count;
    }

    private static bool Augment(int cell, ulong unknown, Span<int> matches, ref ulong visited)
    {
        int row = cell / Cells.Columns,
            column = cell % Cells.Columns;
        for (int direction = 0; direction < 4; direction++)
        {
            int next = direction switch
            {
                0 when row > 0 => cell - Cells.Columns,
                1 when row + 1 < Cells.Rows => cell + Cells.Columns,
                2 when column > 0 => cell - 1,
                3 when column + 1 < Cells.Columns => cell + 1,
                _ => -1,
            };
            if (next < 0 || (unknown & (1UL << next)) == 0 || (visited & (1UL << next)) != 0)
                continue;
            visited |= 1UL << next;
            if (matches[next] < 0 || Augment(matches[next], unknown, matches, ref visited))
            {
                matches[next] = cell;
                return true;
            }
        }
        return false;
    }
}
