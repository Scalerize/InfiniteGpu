using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RegressionLossTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 2]);
    private static readonly TensorSpec Scalar = new(ScalarType.Float32, []);

    [Theory]
    [InlineData(OperationKind.AbsoluteLoss, 1.125f)]
    [InlineData(OperationKind.SquaredLoss, 2.03125f)]
    [InlineData(OperationKind.HuberLoss, .453125f)]
    [InlineData(OperationKind.SmoothL1Loss, .90625f)]
    public void ReducedObjectiveMatchesReference(OperationKind kind, float mean)
    {
        var transition = kind is OperationKind.AbsoluteLoss or OperationKind.SquaredLoss ? 1 : .5f;
        var loss = new RegressionLoss(kind, LossReduction.Mean, transition);
        var region = Program(loss, 4096);
        Assert.Empty(region.Values[^1].Dimensions);
        Compare(region, mean);
    }

    [Theory]
    [InlineData(OperationKind.SquaredLossGradient, 1f, 88, -2f, -.25f, .25f, 2f)]
    [InlineData(OperationKind.HuberLossGradient, .5f, 136, -.25f, -.125f, .125f, .25f)]
    [InlineData(OperationKind.SmoothL1LossGradient, .5f, 152, -.5f, -.25f, .25f, .5f)]
    public void ScalarCotangentRestoresThePredictionShapeWithinBudget(OperationKind kind, float transition,
        long bytes, float a, float b, float c, float d)
    {
        var loss = new RegressionLoss(kind, LossReduction.Mean, transition);
        var region = Program(loss, bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.True(Matrix.Matches(region.Values[^1]));
        Assert.Throws<InvalidDataException>(() => Program(loss, bytes - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(loss, [Matrix, Matrix, Matrix]));
        var flags = new TensorSpec(ScalarType.Bool, [2, 2]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(loss, [Scalar, flags, flags]));
        Compare(region, a, b, c, d);
    }

    [Fact]
    public void RejectsMismatchedTargetsAndOutOfBudgetTemporaryTensors()
    {
        var objective = new RegressionLoss(OperationKind.HuberLoss, LossReduction.Mean, .5f);
        const long required = 2 * 16 + 4 + 7 * 16 + 4 + 3 * sizeof(float);
        var region = Program(objective, required);
        Assert.Equal(required, region.TensorBytes);
        Assert.Equal(36L, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Program(objective, required - 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(objective, [Matrix, Scalar]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(objective, [Matrix, new(ScalarType.Float32, [4])]));
        Assert.Throws<InvalidDataException>(() => new RegressionLoss(OperationKind.SquaredLoss, (LossReduction)42));
        Assert.Throws<InvalidDataException>(() => new RegressionLoss(OperationKind.SmoothL1Loss, LossReduction.None, 0));
        Assert.Throws<InvalidDataException>(() => new RegressionLoss(OperationKind.HuberLoss, LossReduction.Sum, float.NaN));
    }

    private void Compare(Region region, params float[] expected)
    {
        var bytes = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, bytes);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(bytes, default));
        byte[] predictions = B(-2, -.25f, .25f, 2), targets = B(0, 0, 0, 0);
        byte[][] data = region.InputCount == 3 ? [B(2), predictions, targets] : [predictions, targets];
        using var cpu = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(B(expected), Assert.Single(cpu.Run(data, default)));
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is not { } adapter) return;
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
        var kind = region.Steps[0].Operation.Kind;
        ICompiledRegion session;
        try { session = gpu.Compile(region, default); }
        catch (RegionUnavailableException)
        {
            log.WriteLine($"Strict DirectML declined {kind} before execution.");
            return;
        }
        using (session)
        {
            Assert.Equal(B(expected), Assert.Single(session.Run(data, default)));
            log.WriteLine($"Verified {expected.Length} exact {kind} values on strict DirectML.");
        }
    }

    private static Region Program(RegressionLoss loss, long bytes) => loss.Gradient
        ? new([Scalar, Matrix, Matrix], [new(loss, [0, 1, 2])], [3], bytes)
        : new([Matrix, Matrix], [new(loss, [0, 1])], [2], bytes);

    private static byte[] B(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
