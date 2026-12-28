using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class CalibrationSizeTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(128)]
    public void EveryDiscoveryProbeFitsItsOwnBudget(int side)
    {
        var errors = new List<string>();
        foreach (var kind in ProbeKind.All())
        {
            try
            {
                var sample = new CalibrationProbe(kind, side);
                Assert.True(sample.Program.TensorBytes > 0);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException or OverflowException)
            {
                errors.Add($"{kind.Operation} at {side}: {ex.Message}");
            }
        }
        Assert.Empty(errors);
    }
}
