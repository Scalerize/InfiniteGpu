using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using AttributeType = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class TensorSectionTests
{
    [Theory]
    [InlineData(7, false)]
    [InlineData(7, true)]
    [InlineData(11, false)]
    [InlineData(11, true)]
    [InlineData(13, false)]
    [InlineData(13, true)]
    [InlineData(18, false)]
    [InlineData(18, true)]
    public void SplitProjectionsAgreeWithOriginalGraphAndCoordinates(int version, bool sizes)
    {
        int[] widths = sizes ? [2, 1, 3] : version < 18 ? [2, 2, 2] : [3, 3, 2];
        int width = widths.Sum();
        var node = new NodeProto { OpType = "Split", Input = { "data" }, Output = { "a", "b", "c" } };
        node.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeType.Int, I = -1 });
        TensorProto? parameter = null;
        if (sizes && version < 13)
            node.Attribute.Add(new AttributeProto { Name = "split", Type = AttributeType.Ints, Ints = { 2, 1, 3 } });
        else if (sizes)
        {
            node.Input.Add("sizes");
            parameter = new TensorProto { Name = "sizes", DataType = 7, Dims = { 3 }, Int64Data = { 2, 1, 3 } };
        }
        else if (version >= 18)
            node.Attribute.Add(new AttributeProto { Name = "num_outputs", Type = AttributeType.Int, I = 3 });

        long[] shape = [2, width];
        var steps = new List<RegionStep>();
        for (int port = 0; port < 3; ++port)
        {
            var slice = Assert.IsType<SliceOperation>(OnnxOperations.Normalize(node, version, 2,
                parameter, inputShape: shape, output: port));
            steps.Add(new(slice, [0]));
        }
        var region = new Region([new(ScalarType.Float32, shape)], steps, [1, 2, 3], 1 << 20);
        var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default));
        original.OpsetImport.Single().Version = version;
        original.Graph.Initializer.Clear();
        if (parameter != null) original.Graph.Initializer.Add(parameter);
        original.Graph.Input.Single().Name = "data";
        for (int i = 0; i < 3; ++i) original.Graph.Output[i].Name = node.Output[i];
        original.Graph.Node.Clear();
        original.Graph.Node.Add(node);
        var data = Enumerable.Range(0, width * 2).Select(i => i - 10.5f).ToArray();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(original.ToByteArray(), options);
        using var input = OrtValue.CreateTensorValueFromMemory(data, shape);
        using var run = new RunOptions();
        using var outputs = session.Run(run, ["data"], [input], node.Output.ToArray());
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var actual = runtime.Execute(region, [MemoryMarshal.AsBytes(data.AsSpan()).ToArray()], default, default).Tensors;
        int offset = 0;
        for (int i = 0; i < 3; ++i)
        {
            var expected = data.Skip(offset).Take(widths[i]).Concat(data.Skip(width + offset).Take(widths[i])).ToArray();
            Assert.Equal(expected, outputs.ElementAt(i).GetTensorDataAsSpan<float>().ToArray());
            Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(actual[i]).ToArray());
            offset += widths[i];
        }
    }

    [Fact]
    public void BalancedAndChunkedPartitionsHaveDifferentArity()
    {
        var balanced = TensorSection.Sections(6, 4, 3, equal: false);
        Assert.Equal((5L, 1L, 4), (balanced.Start, balanced.Length, balanced.Count));
        var chunk = TensorSection.Chunks(6, 4, 2);
        Assert.Equal((4L, 2L, 3), (chunk.Start, chunk.Length, chunk.Count));
        Assert.Throws<InvalidDataException>(() => TensorSection.Sections(6, 4, 0, equal: true));
        Assert.Throws<InvalidDataException>(() => TensorSection.Chunks(6, 4, 3));
        Assert.Throws<InvalidDataException>(() => OnnxOperations.SplitPart(6, 4, 0, 4, null));
        Assert.Throws<InvalidDataException>(() => OnnxOperations.SplitPart(6, 4, 0, null, null));
    }

    [Fact]
    public void AllLengthsAndCutsAreCheckedBeforeDispatch()
    {
        Assert.Throws<InvalidDataException>(() => TensorSection.Sizes(5, [3, -1, 3], 0));
        Assert.Throws<InvalidDataException>(() => TensorSection.Sizes(5, [3, long.MaxValue], 0));
        Assert.Throws<InvalidDataException>(() => TensorSection.Sizes(5, [3, 1], 0));
        Assert.Throws<InvalidDataException>(() => TensorSection.Sizes(5, [5], -1));
        Assert.Throws<InvalidDataException>(() => TensorSection.FixedWidth(5, 0, 0));
        Assert.Throws<InvalidDataException>(() => TensorSection.Cuts(6, [4, 2], 1).Select(2, 0));
        Assert.Throws<InvalidDataException>(() => TensorSection.Sizes(6, [6, 0], 1).Select(2, 1));
        var selected = TensorSection.Cuts(6, [long.MinValue, -1, long.MaxValue], 1);
        Assert.Equal((0L, 5L, 4), (selected.Start, selected.Length, selected.Count));
        Assert.Equal(6L, TensorSection.FixedWidth(6, long.MaxValue, 0).Length);
        Assert.Equal(long.MaxValue, TensorSection.Chunks(long.MaxValue, 1, 0).Length);
    }

    [Fact]
    public void UnknownLengthsAndInconsistentPortsAreNotFolded()
    {
        var node = new NodeProto { OpType = "Split", Input = { "input", "sizes" }, Output = { "a", "b" } };
        var sizes = new TensorProto { Name = "sizes", DataType = 7, Dims = { 2 }, Int64Data = { 1, 2 } };
        Assert.Null(OnnxOperations.Normalize(node, 18, 1, inputShape: [3]));
        Assert.Null(OnnxOperations.Normalize(node, 18, 1, sizes, inputShape: [3], output: 2));
        Assert.Null(OnnxOperations.Normalize(node, 18, 1, sizes, inputShape: [4]));
        Assert.NotNull(OnnxOperations.Normalize(node, 18, 1, sizes, inputShape: [3]));
        sizes.DataType = 6;
        Assert.Null(OnnxOperations.Normalize(node, 18, 1, sizes, inputShape: [3]));
        sizes.DataType = 7;
        node.Attribute.Add(new AttributeProto { Name = "num_outputs", Type = AttributeType.Int, I = 2 });
        Assert.Null(OnnxOperations.Normalize(node, 18, 1, sizes, inputShape: [3]));
        node.Input.RemoveAt(1);
        Assert.Null(OnnxOperations.Normalize(node, 13, 1, inputShape: [4]));
        node.Attribute[0].I = 3;
        Assert.Null(OnnxOperations.Normalize(node, 18, 1, inputShape: [4]));
        node.Attribute.Clear();
        Assert.Null(OnnxOperations.Normalize(node, 18, 1, inputShape: [4]));
        Assert.Null(OnnxOperations.Normalize(node, 13, 1, inputShape: [3]));
    }
}
