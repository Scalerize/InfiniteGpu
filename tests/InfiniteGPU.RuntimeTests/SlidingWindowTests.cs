using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SlidingWindowTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, false, 224)]
    [InlineData(false, false, 176)]
    [InlineData(true, true, 256)]
    [InlineData(false, true, 128)]
    public void SlidingAndAccumulatingWindowsPreserveAxisOrder(bool reverse, bool last, long bytes)
    {
        long[] shape = last ? [2, 4] : [4, 2];
        long[] windows = last ? [2, 2, 3] : [3, 2, 2];
        var op = new SlidingWindow(last ? -1 : 0, last ? 3 : 2, 1, reverse ? shape : []);
        var input = new TensorSpec(ScalarType.Float32, reverse ? windows : shape);
        Region Build(long limit) => new([input], [new(op, [0])], [1], limit);
        var program = Build(bytes);
        Assert.Equal(bytes, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.Equal((bytes - input.Bytes) / sizeof(float), RegionWork.Estimate(program));
        Assert.Equal(reverse ? shape : windows, program.Values[^1].Dimensions.ToArray());
        var portable = RegionModel.Compile(program, default);
        PortableRoundTrip.Check(program, portable);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(portable, default));
        float[] values = Enumerable.Range(1, reverse ? 12 : 8).Select(i => (float)i).ToArray();
        float[] expected = (reverse, last) switch
        {
            (true, false) => [1, 3, 7, 11, 15, 19, 10, 12],
            (true, true) => [1, 6, 8, 6, 7, 18, 20, 12],
            (false, true) => [1, 2, 3, 2, 3, 4, 5, 6, 7, 6, 7, 8],
            _ => [1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6, 8]
        };
        Verify(program, values, expected);
    }

    [Fact]
    public void SeparateWindowsLeaveGapsAtZeroAndPreserveSignedZeros()
    {
        var op = new SlidingWindow(0, 2, 3, [7]);
        var program = new Region([new(ScalarType.Float32, [2, 2])], [new(op, [0])], [1], 112);
        Verify(program, [-0f, 4, -2, 7], [-0f, 4, 0, -2, 7, 0, 0]);
    }

    [Fact]
    public void WindowsRequireFiniteStaticStorageAndCannotEscapeAsViews()
    {
        var x = new TensorSpec(ScalarType.Float32, [4, 2]);
        var attributes = new AtenArguments(new AtenInteger("dimension", 0), new AtenInteger("size", 2),
            new AtenInteger("step", 1));
        Assert.Throws<NotSupportedException>(() =>
            AtenOperations.Bind(AtenOperations.Resolve("unfold", "")!, [x], attributes));
        Assert.Throws<InvalidDataException>(() => new SlidingWindow(0, 2, 0));
        Assert.Throws<InvalidDataException>(() => new SlidingWindow(0, 0, 1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new SlidingWindow(2, 2, 1), [x]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new SlidingWindow(0, 5, 1), [x]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new SlidingWindow(0, 2, 1, [4]), [x]));
        Assert.Throws<NotSupportedException>(() => RegionShapes.Infer(new SlidingWindow(0, 2, 1),
            [new(ScalarType.Float32, [131074])]));
    }

    private void Verify(Region region, float[] values, float[] expected)
    {
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        byte[][] data = [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()];
        byte[] reference = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        Assert.Equal(reference, Assert.Single(session.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [reference]);
    }
}
