using System.Security.Cryptography;
using System.Text;
using SchaleImRunner.Execution;
using SchaleImRunner.Inference;
using SchaleImRunner.Model;
using SchaleImRunner.Policies;
using SchaleImRunner.Semantics;

namespace SchaleImRunner.Tests;

public class SemanticIdTests
{
    [Test]
    public async Task EachStrategyHasADistinctVersionOneDefinition()
    {
        string[] definitions = StrategyDefinitions
            .All.Select(strategy => Encoding.UTF8.GetString(StrategyDefinitions.Get(strategy)))
            .ToArray();
        await Assert
            .That(definitions.All(id => id.EndsWith("/v1", StringComparison.Ordinal)))
            .IsTrue();
        await Assert.That(definitions.Distinct().Count()).IsEqualTo(definitions.Length);
    }

    [Test]
    public async Task CpuIdentityIncludesTheObservationNumericDependency()
    {
        var preset = new Preset("tiny"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        byte[] actual = SemanticId.ForRuntime([preset], [StrategyId.H11]);
        await Assert
            .That(actual.SequenceEqual(IndependentEncoding(ObservationBundle.NumericProfile)))
            .IsTrue();
        await Assert
            .That(actual.SequenceEqual(IndependentEncoding("future-numeric-profile"u8)))
            .IsFalse();

        byte[] IndependentEncoding(ReadOnlySpan<byte> numericProfile)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
            Text("schaleim-semantic/v1"u8);
            Text("typed-rectangles-5x9/v1"u8);
            Text("runner-cpu-fma-v1"u8);
            Text("kind-mask-order/v1"u8);
            Text(numericProfile);
            writer.Write(1u);
            Text("tiny"u8);
            writer.Write(3u);
            foreach (ItemKind kind in preset.Kinds)
            {
                writer.Write(kind.Height);
                writer.Write(kind.Width);
                writer.Write(kind.Count);
            }
            writer.Write(1u);
            Text("H11"u8);
            Text(StrategyDefinitions.Get(StrategyId.H11));
            writer.Flush();
            return Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(bytes.ToArray())));
            void Text(ReadOnlySpan<byte> value)
            {
                writer.Write((uint)value.Length);
                writer.Write(value);
            }
        }
    }

    [Test]
    public async Task ObservationProfileIsDistinctAndStrategyOrderIndependent()
    {
        byte[] id = SemanticId
            .ForObservation(Presets.All, [StrategyId.L06, StrategyId.L08])
            .ToArray();
        await Assert
            .That(
                SemanticId
                    .ForObservation(Presets.All, [StrategyId.L08, StrategyId.L06])
                    .SequenceEqual(id)
            )
            .IsTrue();
        await Assert
            .That(
                SemanticId
                    .ForReference(Presets.All, [StrategyId.L06, StrategyId.L08])
                    .SequenceEqual(id)
            )
            .IsFalse();
        await Assert
            .That(() =>
            {
                SemanticId.ForObservation(Presets.All, [StrategyId.P01]);
            })
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task BoardSemanticsHaveASeparateStableIdentityIndependentOfScheduleAndSeed()
    {
        var tiny = new Preset("tiny"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        byte[] expected =
            "7A17FCAF84FAB259A8B2365A6E05DA035624CB7A228DB6B502D5D4C3AA20E78A"u8.ToArray();
        await Assert.That(SemanticId.ForBoards([tiny]).SequenceEqual(expected)).IsTrue();
        await Assert
            .That(
                new BoardPlan(1, [tiny], 32).SemanticId.SequenceEqual(
                    new BoardPlan(2, [tiny], 128).SemanticId
                )
            )
            .IsTrue();
        await Assert
            .That(SemanticId.ForReference([tiny], [StrategyId.H11]).SequenceEqual(expected))
            .IsFalse();
        var changed = new Preset("tiny"u8, new(1, 2, 2), new(1, 3, 0), new(2, 2, 0));
        await Assert.That(SemanticId.ForBoards([changed]).SequenceEqual(expected)).IsFalse();
        byte[] all = SemanticId.ForBoards(Presets.All);
        await Assert
            .That(SemanticId.ForBoards([.. Presets.All.Reverse()]).SequenceEqual(all))
            .IsTrue();
    }

    [Test]
    public async Task NonAsciiIdsUseUtf8ByteOrderForCanonicalEncoding()
    {
        var supplementary = new Preset("\U00010000"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        var privateUse = new Preset("\uE000"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        byte[] expected =
            "91883F31CF4770F7D31694C195ADC78A7DF9B98EB1A3CA1ADE87A364D1EC90BC"u8.ToArray();
        await Assert
            .That(
                SemanticId
                    .ForReference([supplementary, privateUse], [StrategyId.H11])
                    .SequenceEqual(expected)
            )
            .IsTrue();
        await Assert
            .That(
                SemanticId
                    .ForReference([privateUse, supplementary], [StrategyId.H11])
                    .SequenceEqual(expected)
            )
            .IsTrue();
    }

    [Test]
    [Arguments(1024)]
    [Arguments(1025)]
    public async Task LongUtf8IdsPreserveCanonicalEncoding(int length)
    {
        byte[] id = new byte[length];
        id.AsSpan().Fill(0x78);
        byte[] expected =
            length == 1024
                ? "3796019230ACA4FB40AF5098A3EB4A607E027AAB776067D30ACB957E8608D3F3"u8.ToArray()
                : "ABF48568BC047F13CBDEADC38E12F8B6180C0C4A1AFA4E3524816BFA8DC9524C"u8.ToArray();
        var preset = new Preset(id, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        await Assert
            .That(SemanticId.ForReference([preset], [StrategyId.H11]).SequenceEqual(expected))
            .IsTrue();
    }

    [Test]
    public async Task CanonicalEncodingHasAStableKnownDigest()
    {
        var preset = new Preset("tiny"u8, new(1, 2, 1), new(1, 3, 0), new(2, 2, 0));
        await Assert
            .That(
                SemanticId
                    .ForReference([preset], [StrategyId.H11])
                    .SequenceEqual(
                        "906D99A7DA042F6CE3A866C43E72F82B294732AB0B3DA2B9CD40A535E45FF480"u8
                    )
            )
            .IsTrue();
    }

    [Test]
    public async Task InputOrderDoesNotChangeTheReferenceContract()
    {
        var strategies = Enum.GetValues<StrategyId>();
        byte[] expected = SemanticId.ForReference(Presets.All, [.. strategies]);
        await Assert
            .That(
                SemanticId
                    .ForReference([.. Presets.All.Reverse()], [.. strategies.Reverse()])
                    .SequenceEqual(expected)
            )
            .IsTrue();
        await Assert.That(expected.Length).IsEqualTo(64);
    }

    [Test]
    public async Task KindOrderCountsAndStrategySetAreSemantic()
    {
        var preset = new Preset("typed"u8, new(1, 2, 1), new(1, 3, 2), new(1, 1, 0));
        byte[] expected = SemanticId.ForReference([preset], [StrategyId.P01]);
        var swapped = new Preset("typed"u8, preset.Kinds.ToArray().Reverse().ToArray());
        var countChanged = new Preset("typed"u8, new(1, 2, 2), new(1, 3, 2), new(1, 1, 0));
        await Assert
            .That(SemanticId.ForReference([swapped], [StrategyId.P01]).SequenceEqual(expected))
            .IsFalse();
        await Assert
            .That(SemanticId.ForReference([countChanged], [StrategyId.P01]).SequenceEqual(expected))
            .IsFalse();
        await Assert
            .That(SemanticId.ForReference([preset], [StrategyId.C06]).SequenceEqual(expected))
            .IsFalse();
        await Assert
            .That(() =>
            {
                SemanticId.ForReference([preset, preset], [StrategyId.P01]);
            })
            .Throws<ArgumentException>();
        await Assert
            .That(() =>
            {
                SemanticId.ForReference([preset], [StrategyId.P01, StrategyId.P01]);
            })
            .Throws<ArgumentException>();
        await Assert
            .That(() =>
            {
                SemanticId.ForReference([preset], [(StrategyId)99]);
            })
            .Throws<ArgumentOutOfRangeException>();
    }
}
