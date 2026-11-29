using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Storage;

namespace SchaleImRunner.Tests;

public class ThrowHelperTests
{
    [Test]
    public void EnumChecksKeepCallerNamesAndUndefinedValues()
    {
        foreach (var defined in Enum.GetValues<RunDevice>())
            ThrowHelper.ThrowIfEnumIsUndefined(defined);
        foreach (var defined in Enum.GetValues<RunStopReason>())
            ThrowHelper.ThrowIfEnumIsUndefined(defined);
        var device = (RunDevice)int.MaxValue;
        RequireRange(() => ThrowHelper.ThrowIfEnumIsUndefined(device), "device", device);
        var reason = (RunStopReason)byte.MaxValue;
        RequireRange(
            () => ThrowHelper.ThrowIfEnumIsUndefined(reason, "storedReason"),
            "storedReason",
            reason
        );
        RequireRange(() => new RunOptions { Device = device }.Validate(), "Device", device);
        RequireRange(
            () => new ObservationBroker(
                new ObservationKernel(),
                NullLogger<ObservationBroker>.Instance,
                TimeProvider.System,
                new() { Device = device }
            ),
            "options",
            device
        );
    }

    [Test]
    public void NullableNumbersMatchRuntimeChecksAndKeepCallerNames()
    {
        CheckNumbers<int>([null, int.MinValue, -1, 0, 1, int.MaxValue]);
        CheckNumbers<long>([null, long.MinValue, -1, 0, 1, long.MaxValue]);
        CheckNumbers<double>(
            [null, double.NaN, double.NegativeInfinity, -1, -0.0, 0, 1, double.PositiveInfinity]
        );
        int? limit = 0;
        RequireRange(
            () => ThrowHelper.ThrowIfNegativeOrZero(limit, "externalLimit"),
            "externalLimit",
            0
        );
    }

    [Test]
    public void NullableTimeSpansMatchRuntimeComparisonsAndKeepCallerNames()
    {
        foreach (TimeSpan? limit in new TimeSpan?[]
        {
            null,
            TimeSpan.MinValue,
            TimeSpan.FromTicks(-1),
            TimeSpan.Zero,
            TimeSpan.FromTicks(1),
            TimeSpan.MaxValue,
        })
        {
            var expected = Capture(() =>
            {
                if (limit is { } value)
                    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, "limit");
            });
            var actual = Capture(() => ThrowHelper.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero));
            SameException(expected, actual);
        }
        TimeSpan? timeout = TimeSpan.Zero;
        RequireRange(
            () => ThrowHelper.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, "externalTimeout"),
            "externalTimeout",
            TimeSpan.Zero
        );
    }

    [Test]
    public async Task OptionalLimitsRejectInvalidValuesAndAllowUnboundedDefaults()
    {
        var preset = new Preset("nullable-limits"u8, new(1, 1, 0), new(1, 1, 0), new(1, 1, 0));
        await using var scheduler = new CpuScheduler(1);
        RequireRange(() => new CpuScheduler(9), "workers", 9);
        foreach (int invalid in new[] { -1, 0 })
        {
            RequireRange(() => new CompiledSampler(preset, maxStates: invalid), "maxStates", invalid);
            RequireRange(() => new CompiledSampler(preset, maxEdges: invalid), "maxEdges", invalid);
            RequireRange(() => new CompiledSampler(preset, maxBytes: invalid), "maxBytes", (long)invalid);
            RequireRange(() => new WorkerArena(maxStates: invalid), "maxStates", invalid);
            RequireRange(() => new WorkerArena(maxBytes: invalid), "maxBytes", (long)invalid);
            RequireRange(() => new ReferenceInference(preset, invalid), "maxStates", invalid);
            RequireRange(() => new CpuScheduler(invalid), "workers", invalid);
            RequireRange(() => new CpuScheduler(queueCapacity: invalid), "queueCapacity", invalid);
            RequireRange(() => new CpuScheduler(workerBytes: invalid), "workerBytes", (long)invalid);
            RequireRange(() => new CpuScheduler(maxStates: invalid), "maxStates", invalid);
            RequireRange(
                () => new ContinuationSolver(scheduler, graphNodeThreshold: invalid),
                "graphNodeThreshold",
                invalid
            );
            RequireRange(
                () => new ContinuationSolver(scheduler, graphEdgeThreshold: invalid),
                "graphEdgeThreshold",
                invalid
            );
            RequireRange(
                () => new ContinuationSolver(scheduler, graphBytesThreshold: invalid),
                "graphBytesThreshold",
                (long)invalid
            );
            foreach (var options in new ObservationBrokerOptions[]
            {
                new() { WorkerBytes = invalid },
                new() { MaxStates = invalid },
            })
                RequireRange(
                    () => new ObservationBroker(
                        new ObservationKernel(),
                        NullLogger<ObservationBroker>.Instance,
                        TimeProvider.System,
                        options
                    ),
                    "options",
                    options.WorkerBytes is { } bytes ? (object)bytes : options.MaxStates!.Value
                );
        }
        using var arena = new WorkerArena();
        if (arena.MaxBytes is not null || arena.MaxStates is not null)
            throw new InvalidOperationException("Null limits no longer mean unbounded.");
        if (new CompiledSampler(preset).Total != 1)
            throw new InvalidOperationException("The unbounded sampler changed its domain.");
        _ = new ReferenceInference(preset);
        _ = new ContinuationSolver(scheduler);
    }

    [Test]
    public void PublicationBoundsIdentifyTheInvalidArgumentBeforeWriting()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".bin");
        foreach (int invalid in new[] { -1, 0 })
            RequireRange(
                () => ReportPublisher.Publish(path, [1], invalid),
                "maximumBytes",
                invalid
            );
        RequireRange(() => ReportPublisher.Publish(path, [], 1), "bytes", 0);
        RequireRange(() => ReportPublisher.Publish(path, [1, 2], 1), "bytes", 2);
        if (File.Exists(path))
            throw new InvalidOperationException("Invalid publication wrote a file.");
    }

    private static void CheckNumbers<T>(T?[] values)
        where T : struct, INumberBase<T>
    {
        foreach (var limit in values)
        {
            var expected = Capture(() =>
            {
                if (limit is { } value)
                    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, "limit");
            });
            var actual = Capture(() => ThrowHelper.ThrowIfNegativeOrZero(limit));
            SameException(expected, actual);
        }
    }

    private static ArgumentOutOfRangeException? Capture(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (ArgumentOutOfRangeException error)
        {
            return error;
        }
    }

    private static void SameException(
        ArgumentOutOfRangeException? expected,
        ArgumentOutOfRangeException? actual
    )
    {
        if (expected?.Message != actual?.Message || !Equals(expected?.ActualValue, actual?.ActualValue))
            throw new InvalidOperationException("Nullable validation differs from the runtime check.");
    }

    private static void RequireRange(Action action, string paramName, object actualValue)
    {
        var error = Capture(action);
        if (error is null || error.ParamName != paramName || !Equals(error.ActualValue, actualValue))
            throw new InvalidOperationException($"Invalid {paramName} lost its parameter name or value.");
    }
}
