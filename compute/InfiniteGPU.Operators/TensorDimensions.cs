namespace InfiniteGPU.Compute.Operators;

/// <summary>Concrete shape rules shared by graph inspection and execution. Null means incompatible operands.</summary>
public static class TensorDimensions
{
    public static long[]? Broadcast(ReadOnlySpan<long> left, ReadOnlySpan<long> right)
    {
        var result = new long[Math.Max(left.Length, right.Length)];
        return BroadcastInto(left, right, result) ? result : null;
    }

    public static long[]? MatMul(ReadOnlySpan<long> left, ReadOnlySpan<long> right)
    {
        if (left.IsEmpty || right.IsEmpty || left[^1] != right[right.Length == 1 ? 0 : right.Length - 2])
            return null;
        var shape = new MatMulRanks(left.Length, right.Length);
        int batch = shape.Promoted - 2;
        var result = new long[shape.Output];
        if (!BroadcastInto(left[..Math.Max(0, left.Length - 2)], right[..Math.Max(0, right.Length - 2)],
            result.AsSpan(0, batch))) return null;
        if (!shape.LeftVector) result[batch] = left[^2];
        if (!shape.RightVector) result[^1] = right[^1];
        return result;
    }

    private static bool BroadcastInto(ReadOnlySpan<long> left, ReadOnlySpan<long> right, Span<long> result)
    {
        for (int i = 1; i <= result.Length; ++i)
        {
            long l = i <= left.Length ? left[^i] : 1;
            long r = i <= right.Length ? right[^i] : 1;
            if (l != r && l != 1 && r != 1) return false;
            // An empty dimension combined with a singleton stays empty.
            result[^i] = l == 1 ? r : l;
        }
        return true;
    }
}

/// <summary>MatMul promotes a left vector to a row and a right vector to a column.</summary>
public readonly record struct MatMulRanks
{
    public bool LeftVector { get; }
    public bool RightVector { get; }
    public int Promoted { get; }
    public int Output => Promoted - (LeftVector ? 1 : 0) - (RightVector ? 1 : 0);
    public int RowAxis => Promoted - 2;
    public int ColumnAxis => Promoted - 1;

    public MatMulRanks(int left, int right)
    {
        if (left < 1 || right < 1) throw new InvalidDataException("A scalar cannot be an operand of MatMul.");
        (LeftVector, RightVector) = (left == 1, right == 1);
        Promoted = Math.Max(2, Math.Max(left, right));
    }
}
