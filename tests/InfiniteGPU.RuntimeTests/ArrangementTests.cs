using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ArrangementTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [2, 3]);
    private static readonly float[] Input = [1, 2, 3, 4, 5, 6];

    [Theory]
    [InlineData("stack", -1, 2)]
    [InlineData("_stack", 1, 1)]
    [InlineData("stack", -3, 0)]
    public void InsertAxisCreatesANewDimension(string name, int dim, int axis)
    {
        var call = Bind(name, [Matrix, Matrix], new(new AtenInteger("dim", dim)));
        int[] shape = axis switch { 2 => [2, 3, 2], _ => [2, 2, 3] };
        float[] expected = axis switch
        {
            0 => [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12],
            1 => [1, 2, 3, 7, 8, 9, 4, 5, 6, 10, 11, 12],
            _ => [1, 7, 2, 8, 3, 9, 4, 10, 5, 11, 6, 12]
        };
        Verify(call, [Input, [7, 8, 9, 10, 11, 12]], shape, expected, 152);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RollWrapsAcrossTheFlattenedBufferOrIndependentAxes(bool flat)
    {
        var call = Bind("roll", [Matrix], new(new AtenIntegers("shifts", flat ? [14] : [1, -1]),
            new AtenIntegers("dims", flat ? [] : [0, -1])));
        Verify(call, [Input], [2, 3], flat ? [5, 6, 1, 2, 3, 4] : [5, 6, 4, 2, 3, 1], flat ? 176 : 184);
    }

    [Theory]
    [InlineData(0, 48)]
    [InlineData(1, 104)]
    [InlineData(2, 112)]
    [InlineData(-1, 104)]
    public void RotateAPlaneOfANonSquareTensor(int k, int bytes)
    {
        var call = Bind("rot90", [Matrix], new(new AtenInteger("k", k)));
        float[] expected = k switch
        {
            0 => Input, 1 => [3, 6, 2, 5, 1, 4], 2 => [6, 5, 4, 3, 2, 1], _ => [4, 1, 5, 2, 6, 3]
        };
        Verify(call, [Input], k % 2 == 0 ? [2, 3] : [3, 2], expected, bytes);
    }

    [Fact]
    public void RejectsMalformedAxesAndIncompatibleShapes()
    {
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new AxisOperation(OperationKind.Stack, 3), [Matrix]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new AxisOperation(OperationKind.Stack, 0),
            [Matrix, new(ScalarType.Float32, [3, 2])]));
        Assert.Throws<InvalidDataException>(() => new TensorRoll([1, 1], []));
        Assert.Throws<InvalidDataException>(() => new TensorRoll([1], [1, 2]));
        Assert.Throws<InvalidDataException>(() => new TensorRoll([], []));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new TensorRoll([3], [-3]), [Matrix]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new QuarterTurn(1, 0, -2), [Matrix]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new QuarterTurn(3, 1, 2), [Matrix]));
    }

    private static PortableOperation Bind(string name, TensorSpec[] inputs, AtenArguments arguments) =>
        AtenOperations.Bind(AtenOperations.Resolve(name, "")!, inputs, arguments);

    private void Verify(PortableOperation call, float[][] values, int[] shape, float[] expected, long budget)
    {
        TensorRegion Build(long bytes) => new(Enumerable.Repeat(Matrix, values.Length).ToArray(),
            [new(call, [.. Enumerable.Range(0, values.Length)])], [values.Length], bytes);
        var region = Build(budget);
        Assert.Equal(budget, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(budget - 1));
        Assert.Equal(Array.ConvertAll(shape, n => (long)n), region.Values[^1].Dimensions.ToArray());
        var model = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, model);
        byte[][] data = Array.ConvertAll(values, v => MemoryMarshal.AsBytes(v.AsSpan()).ToArray());
        byte[] reference = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(reference, Assert.Single(session.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [reference]);
    }
}
