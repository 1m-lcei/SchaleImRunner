using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;

namespace SchaleImRunner.Semantics;

public static class SemanticId
{
    public static ReadOnlySpan<byte> EncodingVersion => "schaleim-semantic/v1"u8;

    public static byte[] ForRun(
        ImmutableArray<Preset> presets,
        ImmutableArray<StrategyId> strategies
    )
    {
        using var stream = new MemoryStream();
        stream.Write("schaleim-run/v1\0events/v1\0report/v1\0"u8);
        stream.Write(ForRuntime(presets, strategies));
        stream.Write(ForBoards(presets));
        byte[] result = new byte[64];
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)), digest);
        if (!Convert.TryToHexString(digest, result, out _))
            ThrowHelper.ThrowIfInvalidOperation(null);
        return result;
    }

    // The reference evaluator has no sampler, book or reporting contract.
    public static byte[] ForReference(
        ImmutableArray<Preset> presets,
        ImmutableArray<StrategyId> strategies
    )
    {
        if (strategies.IsDefaultOrEmpty)
            throw new ArgumentException("Nonempty unique preset and strategy lists are required.");
        return Encode(presets, strategies, false, Policy.ReferenceProfile);
    }

    // Board-only semantics do not claim a production policy/reporting contract.
    public static byte[] ForBoards(ImmutableArray<Preset> presets) =>
        Encode(presets, [], true, "board-generation/v1"u8);

    // Decision and numeric semantics are independent of CPU/GPU placement; excludes journal/reporting.
    public static byte[] ForRuntime(
        ImmutableArray<Preset> presets,
        ImmutableArray<StrategyId> strategies
    )
    {
        if (strategies.IsDefaultOrEmpty)
            throw new ArgumentException(
                "At least one runtime strategy is required.",
                nameof(strategies)
            );
        return Encode(
            presets,
            strategies,
            false,
            Policy.RuntimeProfile,
            ObservationBundle.NumericProfile
        );
    }

    // Observation-only identity excludes the full-run journal and report.
    public static byte[] ForObservation(
        ImmutableArray<Preset> presets,
        ImmutableArray<StrategyId> strategies
    )
    {
        if (strategies.IsDefaultOrEmpty)
            throw new ArgumentException(
                "At least one observation strategy is required.",
                nameof(strategies)
            );
        foreach (var strategy in strategies)
            if (strategy is not (StrategyId.L06 or StrategyId.L08))
                throw new ArgumentException(
                    "Observation evaluation supports L06 and L08.",
                    nameof(strategies)
                );
        return Encode(presets, strategies, false, ObservationBundle.NumericProfile);
    }

    private static byte[] Encode(
        ImmutableArray<Preset> presets,
        ImmutableArray<StrategyId> strategies,
        bool boards,
        ReadOnlySpan<byte> profile,
        ReadOnlySpan<byte> numericDependency = default
    )
    {
        var orderedPresets = Presets.Canonicalize(presets);
        var orderedStrategies = StrategyDefinitions.Canonicalize(strategies);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        WriteText(EncodingVersion);
        WriteText("typed-rectangles-5x9/v1"u8);
        WriteText(profile);
        WriteText("kind-mask-order/v1"u8);
        if (boards)
        {
            WriteText(OrdinalRandom.Version);
            WriteText(OrdinalRandom.Domain);
            WriteText(CompiledSampler.Version);
        }
        if (!numericDependency.IsEmpty)
            WriteText(numericDependency);
        writer.Write((uint)orderedPresets.Length);
        foreach (var preset in orderedPresets)
        {
            WriteText(preset.Id);
            writer.Write((uint)preset.Kinds.Length);
            foreach (var kind in preset.Kinds)
            {
                writer.Write(kind.Height);
                writer.Write(kind.Width);
                writer.Write(kind.Count);
            }
        }
        writer.Write((uint)orderedStrategies.Length);
        foreach (var strategy in StrategyDefinitions.NameOrder)
        {
            if (!orderedStrategies.Contains(strategy))
                continue;
            WriteText(StrategyDefinitions.Name(strategy));
            WriteText(StrategyDefinitions.Get(strategy));
        }
        writer.Flush();
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)), hash);
        byte[] hex = new byte[SHA256.HashSizeInBytes * 2];
        if (!Convert.TryToHexString(hash, hex, out _))
            ThrowHelper.ThrowIfInvalidOperation("Hash output buffer is too small.");
        return hex;

        void WriteText(ReadOnlySpan<byte> bytes)
        {
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }
    }
}
