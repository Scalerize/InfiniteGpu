namespace InfiniteGPU.Runtime;

/// <summary>Scalar predicates resolved by the sender before submitting a dependent program.</summary>
public static class ScalarGuard
{
    public static void Assert(bool condition)
    {
        if (!condition) throw new InvalidDataException("A scalar assertion failed.");
    }

    // Ordinary values have the entire Int64 domain. A size has an implicit lower bound
    // of zero, and ATen reserves upper bounds of two or less for specialized dimensions.
    public static void Range(long size, long? minimum, long? maximum, bool forSize)
    {
        long lower = minimum ?? (forSize ? 0 : long.MinValue);
        long upper = maximum ?? long.MaxValue;
        if (forSize && upper <= 2 || lower > upper || size < lower || size > upper)
            throw new InvalidDataException("Scalar outside the declared range.");
    }
}
