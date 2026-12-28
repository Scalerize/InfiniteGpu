using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class AdjointProductTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Fact]
    public void SyntheticProbesAreBoundToTheConcreteProjectionAndRunOnCpu()
    {
        var cases = ProbeKind.All().Where(p => p.TimeMajor ||
            p.Operation is OperationKind.ConvolutionGradient or OperationKind.ProductGradient).ToArray();
        Assert.Equal(27, cases.Distinct().Count());
        foreach (var key in cases)
        {
            var probe = new CalibrationProbe(key, 5);
            Assert.Equal(key, ProbeKind.Of(probe.Program, probe.Program.Steps[0]));
            var (input, expected) = probe.Data(1);
            Assert.Equal(expected, Assert.Single(Cpu.Execute(probe.Program, input, default, default).Tensors));
        }
    }

    [Theory]
    [InlineData(7, 2, 1, 3, 1, 2)]
    [InlineData(8, 3, 2, 2, 2, 1)]
    [InlineData(9, 2, 1, 1, 3, 2)]
    [InlineData(14, 3, 3, 5, 2, 2)]
    public void WindowAdjointsRespectGroupingPaddingDilationAndRemainder(
        int length, int kernel, int pad, int stride, int dilation, int groups)
    {
        const int batch = 2, channels = 4, outputs = 6;
        int perGroup = channels / groups;
        int rows = (length + 2 * pad - 1 - (kernel - 1) * dilation) / stride + 1;
        var dy = Series(batch * outputs * rows);
        var x = Series(batch * channels * length);
        var weights = Series(outputs * perGroup * kernel);
        var dx = new float[x.Length];
        var dw = new float[weights.Length];
        var db = new float[outputs];
        for (int n = 0; n < batch; ++n)
        for (int j = 0; j < outputs; ++j)
        for (int row = 0; row < rows; ++row)
        {
            float g = dy[(n * outputs + j) * rows + row];
            db[j] += g;
            int first = j / (outputs / groups) * perGroup;
            for (int i = 0; i < perGroup; ++i)
            for (int k = 0; k < kernel; ++k)
            {
                int s = row * stride + k * dilation - pad;
                if ((uint)s >= length) continue;
                int a = (n * channels + first + i) * length + s;
                int b = (j * perGroup + i) * kernel + k;
                dx[a] += g * weights[b];
                dw[b] += g * x[a];
            }
        }

        TensorSpec[] inputs = [new(ScalarType.Float32, [batch, outputs, rows]),
            new(ScalarType.Float32, [batch, channels, length]), new(ScalarType.Float32, [outputs, perGroup, kernel])];
        var forward = new Convolution(1, groups, true, [stride], [pad], [dilation]);
        var steps = Enumerable.Range(0, 3).Select(i =>
            new RegionStep(new ConvolutionGradient(forward, i), [0,1,2])).ToArray();
        var program = new Region(inputs, steps, [3,4,5], 1 << 20);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, steps, [3,4,5], program.TensorBytes - 1));
        Assert.True(RegionWork.Estimate(program) >= dx.Length + db.Length + dw.Length);
        var model = RegionModel.Build(program, default);
        Assert.Contains(model.Graph.Node, n => n.OpType == "Conv");
        Assert.Contains(model.Graph.Node, n => n.OpType == "ConvTranspose");
        if ((length + 2 * pad - 1 - (kernel - 1) * dilation) % stride >= dilation)
            Assert.Contains(model.Graph.Node, n => n.OpType == "Slice");
        var result = Cpu.Execute(program, [Bytes(dy), Bytes(x), Bytes(weights)], default, default);
        Assert.Equal(dx, Floats(result.Tensors[0]));
        Assert.Equal(dw, Floats(result.Tensors[1]));
        Assert.Equal(db, Floats(result.Tensors[2]));
    }

    [Fact]
    public void BatchedLinearProjectsBothProductsAndReducesAllNonFeatureAxes()
    {
        TensorSpec[] inputs = [new(ScalarType.Float32, [2,3,2]),
            new(ScalarType.Float32, [2,3,1]), new(ScalarType.Float32, [2,1])];
        var steps = Enumerable.Range(0, 3).Select(i => new RegionStep(new ProductGradient(true, i), [0,1,2])).ToArray();
        var program = new Region(inputs, steps, [3,4,5], 1 << 20);
        byte[][] data = [Bytes([1,2, 3,4, 5,6, -1,2, -3,4, -5,6]), Bytes([1,1,1, 2,2,2]), Bytes([2,-1])];
        var result = Cpu.Execute(program, data, default, default);
        Assert.Equal(new float[] { 0,2,4,-4,-10,-16 }, Floats(result.Tensors[0]));
        Assert.Equal(new float[] { -9,36 }, Floats(result.Tensors[1]));
        Assert.Equal(new float[] { 0,24 }, Floats(result.Tensors[2]));
    }

    [Fact]
    public void UnknownKernelShapesAndPartialGradientMasksAreRejected()
    {
        var source = AtenOperations.Resolve("_slow_conv2d_backward", "output_mask")!;
        TensorSpec[] tensors = [new(ScalarType.Float32, [2,4,2,3]), new(ScalarType.Float32, [2,3,2,5]),
            new(ScalarType.Float32, [4,3,1,3])];
        AtenArguments Parameters(long kernel, long bias) => new(new AtenIntegers("kernel_size", [1,kernel]),
            new AtenIntegers("stride", [1,1]), new AtenIntegers("padding", [0,0]),
            new AtenIntegers("output_mask", [1,1,bias]));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(source, tensors, Parameters(3, 0)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(source, tensors, Parameters(5, 1)));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(new ConvolutionGradient(new(1, 1, true, [], [], []), 0), tensors));
    }

    private static float[] Series(int length) => [.. Enumerable.Range(0, length).Select(i => (float)((i * 3 + 1) % 7 - 3))];
    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static float[] Floats(byte[] bytes) => MemoryMarshal.Cast<byte, float>(bytes).ToArray();
}
