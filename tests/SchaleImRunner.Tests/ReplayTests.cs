using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Tests;

public class ReplayTests
{
    [Test]
    public async Task SinglePassEncodingMatchesPublicBytesAndLogicalChain()
    {
        var preset = new Preset("trace"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        await using var fixture = new Fixture(new RunPlan(1, [preset], [StrategyId.L15], 1));
        var state = new PublicState(preset);
        var memory = new L15PolicyMemory(0, [1, 2, 3]);
        var key = new GameKey(0, 0, StrategyId.L15);
        var segment = Guid.NewGuid();
        var plan = Policy.Prepare(state, memory);
        var proposal = Policy.Finish(plan, new(plan, 1, Cells.All));
        var observation = new Observation(state, 1, null);
        var next = Policy.Apply(memory, proposal, observation);
        RunEvent[] values =
        [
            RunEvents.Started(key, segment, state, memory),
            RunEvents.Opened(key, segment, proposal, observation, next),
        ];
        byte[] trace = new byte[32],
            expected = new byte[32];
        foreach (var value in values)
        {
            RunEvents.AppendValidated(fixture.Journal, value, trace);
            expected = RunEvents.ExtendTrace(expected, value);
        }
        fixture.Journal.Commit();
        var actual = fixture.Journal.ReadCommitted().ToArray();
        Check(
            trace.SequenceEqual(expected) && actual.Length == values.Length,
            "Trace differs from canonical events."
        );
        for (int i = 0; i < values.Length; i++)
            Check(
                actual[i].SequenceEqual(RunEvents.Encode(values[i])),
                "Journal encoding changed."
            );
    }

    [Test]
    public void BinaryEventsRoundTripAndRejectNoncanonicalMetadata()
    {
        var preset = new Preset("codec"u8, new(5, 9, 1), new(1, 1, 0), new(1, 1, 0));
        var state = new PublicState(preset);
        var memory = PolicyMemory.Create(StrategyId.P01);
        var key = new GameKey(0, 0, StrategyId.P01);
        Guid segment = Guid.NewGuid();
        var plan = Policy.Prepare(state, memory);
        var proposal = Policy.Finish(plan, new(plan, 0, Cells.All));
        var observation = new Observation(state, 0, new(0, Cells.All));
        var next = Policy.Apply(memory, proposal, observation);
        RunEvent[] values =
        [
            RunEvents.Started(key, segment, state, memory),
            RunEvents.Opened(key, segment, proposal, observation, next),
            RunEvents.Failure(key, segment, observation.After, next, RunStopReason.Cancelled),
            RunEvents.Stopped(segment, RunStopReason.Interrupted),
        ];
        var trace = new byte[32];
        Span<byte> stateHash = stackalloc byte[32];
        Span<byte> memoryHash = stackalloc byte[32];
        RunEvents.HashState(observation.After, stateHash);
        RunEvents.HashMemory(next, memoryHash);
        Check(
            stateHash.SequenceEqual(values[1].StateHash)
                && memoryHash.SequenceEqual(values[1].MemoryHash),
            "Caller-owned hash destinations changed the event hashes."
        );
        foreach (RunEvent value in values)
        {
            byte[] bytes = RunEvents.Encode(value);
            byte[] logical = new byte[32 + bytes.Length];
            bytes.CopyTo(logical, 32);
            logical.AsSpan(32 + 12, 16).Clear();
            Check(
                RunEvents
                    .ExtendTrace(new byte[32], value)
                    .AsSpan()
                    .SequenceEqual(SHA256.HashData(logical)),
                "Trace hash differs from the canonical event encoding."
            );
            trace.CopyTo(logical, 0);
            byte[] expectedTrace = SHA256.HashData(logical);
            RunEvents.ExtendTrace(trace, value, trace);
            Check(
                trace.AsSpan().SequenceEqual(expectedTrace),
                "In-place trace update changed the canonical hash chain."
            );
            Check(
                RunEvents.Encode(RunEvents.Decode(bytes)).AsSpan().SequenceEqual(bytes),
                "Binary event is not canonical after decode."
            );
            Reject<InvalidDataException>(() => RunEvents.Decode(bytes.AsSpan(0, bytes.Length - 1)));
            Reject<InvalidDataException>(() =>
                RunEvents.Decode(bytes.Concat(new byte[] { 0 }).ToArray())
            );
            foreach (int offset in new[] { 0, 8, 9, 10, 11, 36 })
            {
                byte[] corrupt = bytes.ToArray();
                corrupt[offset] = 255;
                Reject<InvalidDataException>(() => RunEvents.Decode(corrupt));
            }
        }
        byte[] invalidGeneration = RunEvents.Encode(values[0]);
        BinaryPrimitives.WriteInt32LittleEndian(invalidGeneration.AsSpan(37), 1);
        Reject<InvalidDataException>(() => RunEvents.Decode(invalidGeneration));
        Reject<ArgumentException>(() => RunEvents.Terminal(key, segment, state, memory));
        var recovered = observation.After.RecoverAll();
        var terminalMemory = next with
        {
            Generation = recovered.Generation,
            BoundState = recovered,
        };
        byte[] terminal = RunEvents.Encode(
            RunEvents.Terminal(key, segment, recovered, terminalMemory)
        );
        Check(RunEvents.Decode(terminal).Calls == 45, "Terminal generation was not encoded.");

        var split = new Preset("typed-partition"u8, new(1, 2, 2), new(1, 1, 0), new(1, 1, 0));
        var horizontal = new PublicState(
            split,
            (1UL << 0) | (1UL << 10),
            [new(0, 3), new(0, 3UL << 9)]
        );
        var vertical = new PublicState(
            split,
            horizontal.Opened,
            [new(0, (1UL << 0) | (1UL << 9)), new(0, (1UL << 1) | (1UL << 10))]
        );
        Check(
            horizontal.Revealed == vertical.Revealed
                && !RunEvents
                    .HashState(horizontal)
                    .AsSpan()
                    .SequenceEqual(RunEvents.HashState(vertical)),
            "State hash lost the typed partition."
        );
        Check(
            RunEvents
                .HashMemory(next)
                .AsSpan()
                .SequenceEqual(
                    RunEvents.HashMemory(
                        next with
                        {
                            BoundState = new(
                                preset,
                                observation.After.Opened,
                                observation.After.Discovered
                            ),
                        }
                    )
                ),
            "Memory hash depends on object identity."
        );
    }

    [Test]
    public async Task CommittedL06AndL15PrefixesResumeToTheSameLogicalTrace()
    {
        var preset = new Preset("resume"u8, new(1, 2, 1), new(1, 1, 1), new(5, 8, 1));
        ulong seed = FindL15MissSeed(preset);
        var plan = new RunPlan(seed, [preset], [StrategyId.L06, StrategyId.L15], 1);
        await using var fixture = new Fixture(plan);
        Guid firstSegment = Guid.NewGuid();
        var l06Key = new GameKey(0, 0, StrategyId.L06);
        var l15Key = new GameKey(0, 0, StrategyId.L15);
        var l06 = fixture.NewCursor(l06Key);
        fixture.Append(RunEvents.Started(l06Key, firstSegment, l06.Controller.State, l06.Memory));
        await fixture.OpenAsync(l06Key, firstSegment, l06);
        Check(
            ((L06PolicyMemory)l06.Memory).SecondDiscovery
                && l06.Controller.State.KnownUnopened != 0,
            "L06 prefix did not retain its discovery phase through recovery."
        );
        var l15 = fixture.NewCursor(l15Key);
        fixture.Append(RunEvents.Started(l15Key, firstSegment, l15.Controller.State, l15.Memory));
        while (((L15PolicyMemory)l15.Memory).Order.IsEmpty)
            await fixture.OpenAsync(l15Key, firstSegment, l15);
        Check(
            l15.Controller.State.RemainingCount == 2 && ((L15PolicyMemory)l15.Memory).Cursor > 0,
            "L15 prefix did not retain its miss order."
        );
        fixture.Append(
            RunEvents.Failure(
                l15Key,
                firstSegment,
                l15.Controller.State,
                l15.Memory,
                RunStopReason.Cancelled
            )
        );
        fixture.Append(RunEvents.Stopped(firstSegment, RunStopReason.Cancelled));
        fixture.Journal.Commit();
        var prefix = await RunReplay.ReplayAsync(
            plan,
            fixture.Boards,
            fixture.Journal,
            fixture.Scope
        );
        Check(
            prefix.PlanIdentity.SequenceEqual(plan.Identity)
                && prefix.FailureCount == 1
                && prefix.StoppedSegmentCount == 1,
            "Committed prefix lost validation or diagnostic history."
        );
        Check(
            RunEvents
                .HashMemory(prefix.Games[l15Key].Memory)
                .AsSpan()
                .SequenceEqual(RunEvents.HashMemory(l15.Memory)),
            "L15 retained memory changed on replay."
        );
        Check(
            ((L06PolicyMemory)prefix.Games[l06Key].Memory).SecondDiscovery,
            "L06 phase changed on replay."
        );
        Guid resumedSegment = Guid.NewGuid();
        foreach (var item in prefix.Games)
        {
            var cursor = new Cursor(item.Value.Controller, item.Value.Memory);
            fixture.Append(
                RunEvents.Resumed(item.Key, resumedSegment, cursor.Controller.State, cursor.Memory)
            );
            while (!cursor.Controller.State.IsComplete)
                await fixture.OpenAsync(item.Key, resumedSegment, cursor);
            fixture.Append(
                RunEvents.Terminal(item.Key, resumedSegment, cursor.Controller.State, cursor.Memory)
            );
        }
        fixture.Append(RunEvents.Stopped(resumedSegment, RunStopReason.None));
        fixture.Journal.Commit();
        var resumed = await RunReplay.ReplayAsync(
            plan,
            fixture.Boards,
            fixture.Journal,
            fixture.Scope,
            verifySelections: true
        );
        using var uninterrupted = fixture.CreateJournal("uninterrupted.events");
        foreach (StrategyId strategy in plan.Strategies)
            await fixture.WriteFullAsync(new(0, 0, strategy), Guid.NewGuid(), uninterrupted);
        uninterrupted.Commit();
        var baseline = await RunReplay.ReplayAsync(
            plan,
            fixture.Boards,
            uninterrupted,
            fixture.Scope,
            verifySelections: true
        );
        foreach (var item in resumed.Games)
        {
            var other = baseline.Games[item.Key];
            Check(
                item.Value.Terminal
                    && item.Value.Calls == other.Calls
                    && item.Value.Misses == other.Misses
                    && item.Value.TraceHash.SequenceEqual(other.TraceHash),
                "Resume changed logical events or final consumption."
            );
        }
        Check(resumed.FailureCount == 1, "Successful resume discarded earlier failures.");
    }

    [Test]
    public async Task WrongKeysDuplicateGenerationsHashesObservationsAndTerminalSuffixAreRejected()
    {
        var preset = new Preset("reject-replay"u8, new(5, 9, 1), new(1, 1, 0), new(1, 1, 0));
        var plan = new RunPlan(3, [preset], [StrategyId.P01], 1);
        await using var fixture = new Fixture(plan);
        var key = new GameKey(0, 0, StrategyId.P01);
        Guid segment = Guid.NewGuid();
        var cursor = fixture.NewCursor(key);
        var events = new List<byte[]>
        {
            RunEvents.Encode(
                RunEvents.Started(key, segment, cursor.Controller.State, cursor.Memory)
            ),
        };
        while (!cursor.Controller.State.IsComplete)
            events.Add(
                RunEvents.Encode(await fixture.OpenAsync(key, segment, cursor, append: false))
            );
        byte[] terminal = RunEvents.Encode(
            RunEvents.Terminal(key, segment, cursor.Controller.State, cursor.Memory)
        );
        var failure = RunEvents.Encode(
            RunEvents.Failure(
                key,
                segment,
                new PublicState(preset),
                PolicyMemory.Create(key.Strategy),
                RunStopReason.DeviceFailure
            )
        );
        byte[] wrongKey = events[0].ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(wrongKey.AsSpan(28), 1);
        byte[] wrongHash = events[1].ToArray();
        wrongHash[73] ^= 1;
        byte[] wrongObservation = events[1].ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(wrongObservation.AsSpan(53), 1);
        byte[][][] invalid =
        [
            [wrongKey],
            [events[0], failure, events[1]],
            [events[0], failure, failure],
            [
                events[0],
                failure,
                RunEvents.Encode(RunEvents.Stopped(segment, RunStopReason.Cancelled)),
            ],
            [events[1]],
            [events[0], events[1], events[1]],
            [events[0], wrongHash],
            [events[0], wrongObservation],
            [events[0], events[0]],
            events.Concat([terminal, events[1]]).ToArray(),
        ];
        for (int i = 0; i < invalid.Length; i++)
        {
            using var journal = fixture.CreateJournal($"invalid-{i}.events");
            foreach (byte[] value in invalid[i])
                journal.Append(value);
            journal.Commit();
            await RejectAsync<InvalidDataException>(() =>
                RunReplay.ReplayAsync(plan, fixture.Boards, journal, fixture.Scope)
            );
        }
        await RejectAsync<OperationCanceledException>(() =>
            RunReplay.ReplayAsync(
                plan,
                fixture.Boards,
                fixture.Journal,
                fixture.Scope,
                cancellationToken: new(true)
            )
        );
    }

    [Test]
    public async Task B2IsCapturedAfterRecoveryAndM2CountsOnlyFinalItemMisses()
    {
        var preset = new Preset("b2-replay"u8, new(1, 2, 1), new(1, 1, 1), new(5, 8, 1));
        var sampler = new CompiledSampler(preset);
        ulong seed = 0;
        for (; seed < 1000; seed++)
        {
            var candidate = new BoardPlan(seed, [preset], 1);
            Placement[] board = sampler.Unrank(candidate.DrawRank(0, 0, sampler.Total));
            if (
                board.First(p => p.Kind == 1).Mask == (1UL << 18)
                || board.First(p => p.Kind == 1).Mask == (1UL << 26)
            )
                break;
        }
        Check(seed < 1000, "Could not find the central-singleton B2 fixture.");
        var plan = new RunPlan(seed, [preset], [StrategyId.P01], 1);
        await using var fixture = new Fixture(plan);
        var key = new GameKey(0, 0, StrategyId.P01);
        var cursor = fixture.NewCursor(key);
        Guid segment = Guid.NewGuid();
        Placement[] actual = fixture.Boards.Read(0).Placements.ToArray();
        fixture.Append(RunEvents.Started(key, segment, cursor.Controller.State, cursor.Memory));
        await fixture.OpenAsync(
            key,
            segment,
            cursor,
            Cells.First(actual.First(p => p.Kind == 2).Mask)
        );
        while (cursor.Controller.State.KnownUnopened != 0)
            await fixture.OpenAsync(key, segment, cursor);
        await fixture.OpenAsync(
            key,
            segment,
            cursor,
            Cells.First(actual.First(p => p.Kind == 1).Mask)
        );
        var analysis = new ReferenceInference(preset).Analyze(cursor.Controller.State);
        ulong domino = actual.First(p => p.Kind == 0).Mask;
        int miss = Cells.First(analysis.G & ~domino);
        await fixture.OpenAsync(key, segment, cursor, miss);
        while (!cursor.Controller.State.IsComplete)
            await fixture.OpenAsync(key, segment, cursor);
        fixture.Append(RunEvents.Terminal(key, segment, cursor.Controller.State, cursor.Memory));
        fixture.Journal.Commit();
        var replay = await RunReplay.ReplayAsync(
            plan,
            fixture.Boards,
            fixture.Journal,
            fixture.Scope
        );
        var game = replay.Games[key];
        Check(
            game.B2Reached && game.W2Star == 3 && game.M2 == 1,
            "B2/W2*/M2 used recovery calls or the wrong stage."
        );
        Check(game.Calls == preset.Area + game.Misses, "Terminal C=A+M failed.");
    }

    private static ulong FindL15MissSeed(Preset preset)
    {
        var sampler = new CompiledSampler(preset);
        var evaluator = new ReferencePolicyEvaluator(preset);
        for (ulong seed = 0; seed < 1000; seed++)
        {
            var plan = new BoardPlan(seed, [preset], 1);
            Placement[] board = sampler.Unrank(plan.DrawRank(0, 0, sampler.Total));
            var controller = new GameController(preset, board);
            var memory = PolicyMemory.Create(StrategyId.L15);
            while (controller.State.RemainingCount > 2 || controller.State.KnownUnopened != 0)
            {
                var request = Policy.PrepareReference(controller.State, memory);
                var proposal = Policy.Finish(request, evaluator.Evaluate(request));
                var observed = controller.Open(proposal.Cell);
                memory = Policy.Apply(memory, proposal, observed);
            }
            var next = Policy.PrepareReference(controller.State, memory);
            int cell = evaluator.Evaluate(next).Cell;
            if (board.All(p => (p.Mask & (1UL << cell)) == 0))
                return seed;
        }
        throw new InvalidOperationException("Could not find a retained-miss L15 board.");
    }

    private sealed class Cursor(GameController controller, PolicyMemory memory)
    {
        public GameController Controller { get; } = controller;
        public PolicyMemory Memory { get; set; } = memory;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string directory = Path.Combine(
            Path.GetTempPath(),
            "schale-replay-" + Guid.NewGuid()
        );
        private readonly EventJournalFactory journals = new(
            NullLogger<EventJournal>.Instance,
            TimeProvider.System
        );
        public RunPlan Plan { get; }
        public BoardStore Boards { get; }
        public EventJournal Journal { get; }
        public PolicyEvaluationScope Scope { get; }

        public Fixture(RunPlan plan)
        {
            Plan = plan;
            Directory.CreateDirectory(directory);
            var samplers = new CompiledSampler[plan.Presets.Length];
            for (int i = 0; i < samplers.Length; i++)
                samplers[i] = new(plan.Presets[i]);
            Boards = new BoardStoreFactory(
                NullLogger<BoardStore>.Instance,
                TimeProvider.System
            ).Create(
                Path.Combine(directory, "boards.bin"),
                plan.Boards,
                ImmutableCollectionsMarshal.AsImmutableArray(samplers)
            );
            for (int i = 0; i < samplers.Length; i++)
            for (int ordinal = 0; ordinal < plan.BoardsPerPreset; ordinal++)
            {
                UInt128 rank = plan.Boards.DrawRank(i, ordinal, samplers[i].Total);
                Boards.Append(i, ordinal, rank, samplers[i].Unrank(rank));
            }
            Boards.Commit();
            Journal = CreateJournal("events.bin");
            Scope = new PolicyEvaluatorFactory(
                new ObservationBrokerFactory(
                    new ObservationKernel(),
                    NullLogger<ObservationBroker>.Instance,
                    TimeProvider.System
                )
            ).Create(new() { Workers = 1, MaxPending = 4 });
        }

        public EventJournal CreateJournal(string name) =>
            journals.Create(Path.Combine(directory, name), Plan.Identity);

        public Cursor NewCursor(GameKey key) =>
            new(
                new(
                    Plan.Presets[key.PresetIndex],
                    Boards.Read(key.PresetIndex * Plan.BoardsPerPreset + key.Ordinal).Placements
                ),
                PolicyMemory.Create(key.Strategy)
            );

        public void Append(RunEvent value) => Journal.Append(RunEvents.Encode(value));

        public async Task<RunEvent> OpenAsync(
            GameKey key,
            Guid segment,
            Cursor cursor,
            int? selected = null,
            bool append = true,
            EventJournal? target = null
        )
        {
            var request = Policy.Prepare(cursor.Controller.State, cursor.Memory);
            PolicyEvaluation evaluation;
            if (selected is { } cell)
            {
                var analysis = new ReferenceInference(cursor.Controller.State.Preset).Analyze(
                    cursor.Controller.State
                );
                evaluation = new(request, cell, analysis.G);
            }
            else
                evaluation = await Scope
                    .ForPreset(cursor.Controller.State.Preset)
                    .EvaluateAsync(request);
            var proposal = Policy.Finish(request, evaluation);
            var observed = cursor.Controller.Open(proposal.Cell);
            cursor.Memory = Policy.Apply(cursor.Memory, proposal, observed);
            RunEvent value = RunEvents.Opened(key, segment, proposal, observed, cursor.Memory);
            if (append)
                (target ?? Journal).Append(RunEvents.Encode(value));
            return value;
        }

        public async Task WriteFullAsync(GameKey key, Guid segment, EventJournal journal)
        {
            var cursor = NewCursor(key);
            journal.Append(
                RunEvents.Encode(
                    RunEvents.Started(key, segment, cursor.Controller.State, cursor.Memory)
                )
            );
            while (!cursor.Controller.State.IsComplete)
                await OpenAsync(key, segment, cursor, target: journal);
            journal.Append(
                RunEvents.Encode(
                    RunEvents.Terminal(key, segment, cursor.Controller.State, cursor.Memory)
                )
            );
        }

        public async ValueTask DisposeAsync()
        {
            await Scope.DisposeAsync();
            Journal.Dispose();
            Boards.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Reject<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task RejectAsync<T>(Func<Task<ReplaySnapshot>> action)
        where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
