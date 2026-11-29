using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SchaleImRunner;

internal static class ThrowHelper
{
    public static void ThrowIfNegativeOrZero<T>(
        T? value,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
        where T : struct, INumberBase<T>
    {
        if (value is { } number)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number, paramName);
    }

    public static void ThrowIfLessThanOrEqual<T>(
        T? value,
        T other,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
        where T : struct, IComparable<T>
    {
        if (value is { } comparable)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(comparable, other, paramName);
    }

    public static void ThrowIfEnumIsUndefined<TEnum>(
        TEnum value,
        [CallerArgumentExpression(nameof(value))] string? paramName = null
    )
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
            ThrowUndefinedEnum(value, paramName);
    }

    [DoesNotReturn]
    private static void ThrowUndefinedEnum<TEnum>(TEnum value, string? paramName)
        where TEnum : struct, Enum =>
        throw new ArgumentOutOfRangeException(
            paramName,
            value,
            $"Undefined value for {typeof(TEnum).Name}."
        );

    [DoesNotReturn]
    public static void ThrowIfInvalidOperation(string? message)
    {
        throw new InvalidOperationException(message);
    }

    [DoesNotReturn]
    public static T ThrowIfInvalidOperation<T>(string? message)
    {
        throw new InvalidOperationException(message);
    }
}
