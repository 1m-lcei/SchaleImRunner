using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace SchaleImRunner.Policies;

public enum StrategyId
{
    G07 = 0,
    C06 = 1,
    P01 = 2,
    L06 = 3,
    L08 = 4,
    L15 = 5,
    H11 = 6,
    G10 = 7,
}

public static class StrategyDefinitions
{
    public const string DefaultIds = "G10,C06,P01,L06,L08,L15,H11";
    public static ImmutableArray<StrategyId> All { get; } =
    [
        StrategyId.G07,
        StrategyId.C06,
        StrategyId.P01,
        StrategyId.L06,
        StrategyId.L08,
        StrategyId.L15,
        StrategyId.H11,
        StrategyId.G10,
    ];
    public static ImmutableArray<StrategyId> Main { get; } =
    [
        StrategyId.C06,
        StrategyId.P01,
        StrategyId.L06,
        StrategyId.L08,
        StrategyId.L15,
        StrategyId.H11,
        StrategyId.G10,
    ];
    private static readonly ImmutableArray<StrategyId> books = [StrategyId.C06, StrategyId.P01];
    internal static readonly ImmutableArray<StrategyId> NameOrder =
    [
        StrategyId.C06,
        StrategyId.G07,
        StrategyId.G10,
        StrategyId.H11,
        StrategyId.L06,
        StrategyId.L08,
        StrategyId.L15,
        StrategyId.P01,
    ];
    private static readonly Dictionary<int, ImmutableArray<StrategyId>> selections = new();

    internal static ImmutableArray<StrategyId> FromMask(
        int mask,
        ImmutableArray<StrategyId> supplied = default
    )
    {
        int full = (1 << All.Length) - 1;
        if (mask == full)
            return All;
        if (mask == (full & ~(1 << (int)StrategyId.G07)))
            return Main;
        if (mask == ((1 << (int)StrategyId.C06) | (1 << (int)StrategyId.P01)))
            return books;
        lock (selections)
        {
            if (selections.TryGetValue(mask, out var existing))
                return existing;
            if (!supplied.IsDefault)
            {
                var ordered = supplied.Sort();
                selections.Add(mask, ordered);
                return ordered;
            }
            var values = new StrategyId[BitOperations.PopCount((uint)mask)];
            int next = 0;
            foreach (var strategy in All)
                if ((mask & (1 << (int)strategy)) != 0)
                    values[next++] = strategy;
            var selection = ImmutableCollectionsMarshal.AsImmutableArray(values);
            selections.Add(mask, selection);
            return selection;
        }
    }

    public static ImmutableArray<StrategyId> Select(string text)
    {
        if (text == DefaultIds)
            return Main;
        int mask = 0;
        foreach (string name in text.Split(',', StringSplitOptions.TrimEntries))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            int bit = 0;
            foreach (var strategy in All)
                if (Name(strategy).SequenceEqual(bytes))
                {
                    bit = 1 << (int)strategy;
                    break;
                }
            if (bit == 0)
                throw new ArgumentException($"Unknown strategy: {name}", nameof(text));
            if ((mask & bit) != 0)
                throw new ArgumentException("Duplicate strategy.", nameof(text));
            mask |= bit;
        }
        return FromMask(mask);
    }

    internal static ImmutableArray<StrategyId> Canonicalize(ImmutableArray<StrategyId> strategies)
    {
        int mask = 0;
        if (!strategies.IsDefault)
            foreach (var strategy in strategies)
            {
                _ = Get(strategy);
                int bit = 1 << (int)strategy;
                if ((mask & bit) != 0)
                    throw new ArgumentException("Duplicate strategy.", nameof(strategies));
                mask |= bit;
            }
        return FromMask(mask, strategies);
    }

    public static ReadOnlySpan<byte> Name(StrategyId strategy) =>
        strategy switch
        {
            StrategyId.G07 => "G07"u8,
            StrategyId.G10 => "G10"u8,
            StrategyId.C06 => "C06"u8,
            StrategyId.P01 => "P01"u8,
            StrategyId.L06 => "L06"u8,
            StrategyId.L08 => "L08"u8,
            StrategyId.L15 => "L15"u8,
            StrategyId.H11 => "H11"u8,
            _ => throw new ArgumentOutOfRangeException(nameof(strategy)),
        };

    public static ReadOnlySpan<byte> Get(StrategyId strategy) =>
        strategy switch
        {
            StrategyId.G07 => "g07-fixed-grid-support/v1"u8,
            StrategyId.G10 => "g10-fixed-grid-max-hit-single-item-rollout/v1"u8,
            StrategyId.C06 => "c06-min-hitting-set-replan/v1"u8,
            StrategyId.P01 => "p01-max-hit-symmetry-then-original-continuation/v1"u8,
            StrategyId.L06 => "l06-first-hit-second-search-cycle/v1"u8,
            StrategyId.L08 => "two-step-expected-misses-replan/v1"u8,
            StrategyId.L15 => "p01-first-discovery-single-advance-or-insertion/v1"u8,
            StrategyId.H11 => "cover-hit-gear-change/v1"u8,
            _ => throw new ArgumentOutOfRangeException(nameof(strategy)),
        };
}
