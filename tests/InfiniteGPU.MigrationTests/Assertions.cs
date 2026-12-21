using System.Runtime.CompilerServices;

namespace InfiniteGPU.MigrationTests;

internal static class Assertions
{
    internal static void Require(bool expected, [CallerArgumentExpression(nameof(expected))] string? expression = null)
    {
        if (!expected) throw new InvalidOperationException($"Failed migration assertion: {expression}");
    }
}
