using System.Runtime.InteropServices;
using InfiniteGPU.Runtime;
using Microsoft.ML.OnnxRuntime;
using Xunit.Abstractions;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class CenterCropPadTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(-1, -2, -1, 0, 0f)]
    [InlineData(-1, 1, -2, 2, -5.5f)]
    [InlineData(2, -1, -1, 3, 7.25f)]
    [InlineData(2, -1, -1, 3, -0.0f)]
    public void CropBeforeAddingAnyBorders(int top, int left, int bottom, int right, float value)
    {
        float[] source = Enumerable.Range(1, 20).Select(i => (float)i).ToArray();
        byte[][] data = [MemoryMarshal.AsBytes(source.AsSpan()).ToArray()];
        var padding = new TensorPadding([top, left, bottom, right], value: value);
        var region = new Runtime.TensorRegion([new(ScalarType.Float32, [4, 5])],
            [new(padding, [0])], [1], 1 << 20);
        int height = 4 + top + bottom, width = 5 + left + right;
        float[] expected = new float[height * width];
        for (int row = 0; row < height; ++row)
            for (int column = 0; column < width; ++column)
                expected[row * width + column] =
                    (uint)(row - top) < 4 && (uint)(column - left) < 5
                        ? source[(row - top) * 5 + column - left] : value;

        var model = RegionModel.Build(region, default, directMl: true);
        Assert.Equal("Slice", model.Graph.Node[0].OpType);
        Assert.Equal(padding.Extends ? 2 : 1, model.Graph.Node.Count);
        if (padding.Extends) Assert.Equal("Pad", model.Graph.Node[1].OpType);
        byte[] reference = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        Assert.Equal(reference, OnnxRevisionTests.RunOriginal(model, region, data, options));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [reference]);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public void PreservesAxisOrderAndRejectsAnUnboundOrAmbiguousSize(int type)
    {
        var node = new NodeProto { OpType = "CenterCropPad", Input = { "data", "shape" }, Output = { "out" } };
        var shape = new TensorProto { Name = "shape", DataType = type, Dims = { 2 } };
        if (type == 6) shape.Int32Data.Add(new[] { 12, 3 });
        else shape.Int64Data.Add(new[] { 12L, 3L });
        var axes = new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
            Ints = { -1, 1 } };
        node.Attribute.Add(axes);
        PortableOperation? Bind(TensorProto? size) =>
            OnnxOperations.Normalize(node, 18, 3, size, inputShape: [2, 6, 9]);
        var padding = Assert.IsType<TensorPadding>(Bind(shape));
        Assert.Equal([0L, -1, 1, 0, -2, 2], padding.Pads.ToArray());
        Assert.Equal([2L, 3, 12], padding.OutputShape([2, 6, 9]));
        Assert.Null(Bind(null));
        Assert.Null(OnnxOperations.Normalize(node, 18, 3, shape));
        shape.Name = "other";
        Assert.Null(Bind(shape));
        shape.Name = "shape";
        axes.Ints[1] = 2;
        Assert.Null(Bind(shape));
        axes.Ints[1] = -4;
        Assert.Null(Bind(shape));
        node.Attribute.Clear();
        Assert.Null(Bind(shape));
    }
}
