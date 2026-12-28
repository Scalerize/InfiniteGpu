using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Attr = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class DeformableTests
{
    internal static void Source(ModelProto model, DeformableConvolution op)
    {
        var graph = model.Graph;
        graph.Node.Clear();
        graph.Initializer.Clear();
        var filter = op.Filter;
        var node = new NodeProto
        {
            OpType = "DeformConv", Input = { graph.Input.Select(x => x.Name) }, Output = { graph.Output[0].Name },
            Attribute =
            {
                new AttributeProto { Name = "offset_group", Type = Attr.Int, I = op.OffsetGroups },
                new AttributeProto { Name = "group", Type = Attr.Int, I = filter.Groups },
                new AttributeProto { Name = "pads", Type = Attr.Ints,
                    Ints = { filter.Axes.Select(a => a.Before), filter.Axes.Select(a => a.After) } },
                new AttributeProto { Name = "strides", Type = Attr.Ints, Ints = { filter.Axes.Select(a => a.Stride) } },
                new AttributeProto { Name = "dilations", Type = Attr.Ints, Ints = { filter.Axes.Select(a => a.Dilation) } }
            }
        };
        if (op.Modulated && !filter.HasBias) node.Input.Insert(3, "");
        graph.Node.Add(node);
    }

    internal static byte[] Reference(ModelProto model, Region program, byte[][] data, SessionOptions options, byte[] scalar)
    {
        try { return OnnxRevisionTests.RunOriginal(model, program, data, options); }
        catch (OnnxRuntimeException e) when (e.Message.StartsWith(
            "[ErrorCode:NotImplemented] Could not find an implementation for DeformConv", StringComparison.Ordinal))
        {
            // The desktop ABI has no native DeformConv. In this process the reference
            // is direct interpolation in pixel space. See IsolationTests --extended-oracle.
            return scalar;
        }
    }

    [Fact]
    public void GroupingOffsetsBiasAndMaskAreIndependent()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var keys = ProbeKind.All().Where(p => p.Operation == OperationKind.DeformConv).ToArray();
        Assert.Equal(16, keys.Distinct().Count());
        foreach (var key in keys)
        {
            var probe = new CalibrationProbe(key, 2);
            var (data, expected) = probe.Data(5);
            var region = probe.Program;
            var step = Assert.Single(region.Steps);
            Assert.Equal(key, ProbeKind.Of(region, step));
            var model = RegionModel.Build(region, default);
            Source(model, Assert.IsType<DeformableConvolution>(step.Operation));
            var bound = Assert.IsType<DeformableConvolution>(OnnxOperations.Normalize(Assert.Single(model.Graph.Node), 22, 4));
            var rebound = new Region([.. region.Values.Take(region.InputCount)], [new(bound, step.Inputs)],
                [region.InputCount], region.TensorBytes);
            var actual = runtime.Execute(rebound, data, default, default);
            SpatialNormTests.Compare("DeformConv", expected, Assert.Single(actual.Tensors));
        }
    }

    [Fact]
    public void ZeroOffsetsReproduceStridedDilatedConvolution()
    {
        var filter = new Convolution(2, 1, true, [2, 1], [1, 0, 0, 2], [1, 2]);
        TensorSpec[] source = [new(ScalarType.Float32, [1, 2, 5, 6]),
            new(ScalarType.Float32, [3, 2, 2, 2]), new(ScalarType.Float32, [3])];
        var conv = new Region(source, [new(filter, [0, 1, 2])], [3], 1 << 20);
        var delta = new TensorSpec(ScalarType.Float32, [1, 8, 3, 6]);
        TensorSpec[] inputs = [source[0], source[1], delta, source[2]];
        var op = new DeformableConvolution(filter);
        Region Build(long budget) => new(inputs, [new(op, [0, 1, 2, 3])], [4], budget);
        var region = Build(1 << 20);
        Assert.Throws<InvalidDataException>(() => Build(region.TensorBytes - 1));
        Assert.True(RegionWork.Estimate(region) > RegionWork.Estimate(conv));
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        byte[][] data = source.Select(t => new byte[t.Bytes]).ToArray();
        foreach (var raw in data)
        {
            var values = MemoryMarshal.Cast<byte, float>(raw);
            for (int i = 0; i < values.Length; ++i) values[i] = (i % 7 - 3) / 8f;
        }
        var expected = runtime.Execute(conv, data, default, default);
        var actual = runtime.Execute(region, [data[0], data[1], new byte[delta.Bytes], data[2]], default, default);
        SpatialNormTests.Compare("Conv", Assert.Single(expected.Tensors), Assert.Single(actual.Tensors));
    }

    [Fact]
    public void MalformedSpatialAndGroupContractsAreRejected()
    {
        var conv = new Convolution(2, 1, false, [], [], []);
        var x = new TensorSpec(ScalarType.Float32, [1, 2, 3, 3]);
        var w = new TensorSpec(ScalarType.Float32, [2, 2, 1, 1]);
        var delta = new TensorSpec(ScalarType.Float32, [1, 2, 3, 3]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new DeformableConvolution(conv, 3), [x, w, delta]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new DeformableConvolution(conv, 1, true), [x, w, delta, x]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new DeformableConvolution(conv), [x, w, w]));
        var node = new NodeProto { OpType = "DeformConv", Input = { "x", "w", "delta" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(node, 19, 5));
        node.Attribute.Add(new AttributeProto { Name = "offset_group", Type = Attr.Int, I = 0 });
        Assert.Null(OnnxOperations.Normalize(node, 22, 4));
    }
}
