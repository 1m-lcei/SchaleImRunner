using System.Numerics;

namespace SchaleImRunner.Model;

public static class Cells
{
    public const int Rows = 5,
        Columns = 9,
        Count = Rows * Columns;
    public const ulong All = (1UL << Count) - 1;
    public const int StackallocThreshold = 1024;

    public static ulong Bit(int cell)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cell);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(cell, Count);
        return 1UL << cell;
    }

    public static void Validate(ulong mask)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(mask, All);
    }

    public static int First(ulong mask)
    {
        Validate(mask);
        ArgumentOutOfRangeException.ThrowIfZero(mask);
        return BitOperations.TrailingZeroCount(mask);
    }

    public static CellIndices Indices(ulong mask)
    {
        Validate(mask);
        return new(mask);
    }

    public readonly struct CellIndices
    {
        private readonly ulong mask;

        internal CellIndices(ulong mask) => this.mask = mask;

        public Enumerator GetEnumerator() => new(mask);

        public struct Enumerator
        {
            private ulong remaining;

            internal Enumerator(ulong mask) => remaining = mask;

            public int Current { get; private set; }

            public bool MoveNext()
            {
                if (remaining == 0)
                    return false;
                Current = BitOperations.TrailingZeroCount(remaining);
                remaining &= remaining - 1;
                return true;
            }
        }
    }

    public static ulong Rectangle(int row, int column, int height, int width)
    {
        if (
            row < 0
            || column < 0
            || height < 1
            || width < 1
            || height > Rows
            || width > Columns
            || row > Rows - height
            || column > Columns - width
        )
            throw new ArgumentOutOfRangeException(nameof(row), "Rectangle must fit the board.");
        ulong mask = 0;
        for (int r = row; r < row + height; r++)
        for (int c = column; c < column + width; c++)
            mask |= 1UL << (r * Columns + c);
        return mask;
    }

    /// <summary>Returns freshly owned placement masks in coordinate order.</summary>
    public static ulong[] Placements(int height, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        Span<ulong> masks = stackalloc ulong[2 * Count];
        int count = AddPlacements(height, width, masks);
        if (height != width)
            count += AddPlacements(width, height, masks[count..]);
        masks[..count].Sort();
        return masks[..count].ToArray();
    }

    private static int AddPlacements(int height, int width, Span<ulong> output)
    {
        if (height > Rows || width > Columns)
            return 0;
        int count = 0;
        for (int row = 0; row <= Rows - height; row++)
        for (int column = 0; column <= Columns - width; column++)
            output[count++] = Rectangle(row, column, height, width);
        return count;
    }
}
