using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeType = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ChannelNormalizationTests
{
    private const float Epsilon = .03125f;
    private static TensorSpec F(params long[] dims) => new(ScalarType.Float32, dims);
    private static readonly TensorSpec[] Specs = [F(2, 4, 2, 3), F(4), F(4)];

    [Theory]
    [InlineData(0, 7)]
    [InlineData(0, 22)]
    [InlineData(1, 21)]
    [InlineData(2, 21)]
    [InlineData(4, 21)]
    public void OnnxAndAtenProduceTheSameChannelAffineProgram(int groups, int opset)
    {
        var (program, inputs, expected) = Sample(groups, opset);
        Assert.Equal(18, ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default)).OpsetImport.Single().Version);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, inputs, default, default);
        Compare(expected, Assert.Single(result.Tensors), 2e-6f);
        Assert.Throws<InvalidDataException>(() =>
            new Region(Specs, program.Steps, [3], program.TensorBytes - 1));
    }

    [Fact]
    public void RefuseOldSemanticsWrongGroupsRunningBuffersAndUnsafeTypes()
    {
        var node = Node(2);
        Assert.Null(OnnxOperations.Normalize(node, 18, 4));
        Assert.Null(OnnxOperations.Normalize(node, 21, 2));
        node.Attribute.Add(new AttributeProto { Name = "stash_type", I = 10, Type = AttributeType.Int });
        Assert.Null(OnnxOperations.Normalize(node, 21, 4));
        node.Attribute.Clear();
        Assert.Null(OnnxOperations.Normalize(node, 21, 4));
        node = Node(0);
        node.Attribute[0].F = float.NaN;
        Assert.Null(OnnxOperations.Normalize(node, 22, 4));
        var instance = AtenOperations.Resolve("instance_norm", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(instance, Specs, Arguments(0, false)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(instance, [.. Specs, F(4), F(4)], Arguments(0)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(instance, [Specs[0], F(4)], Arguments(0)));
        var grouped = new ChannelNormalization(OperationKind.GroupNormalization, 2, Epsilon);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(grouped, [F(1, 3, 5), F(3), F(3)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(grouped, [F(1, 2, 1), F(2), F(2)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(grouped, [Specs[0], F(2), F(2)]));
        Assert.Throws<InvalidDataException>(() =>
            RegionShapes.Infer(grouped, [Specs[0], F(4), new(ScalarType.Bool, [4])]));
        Assert.Throws<InvalidDataException>(() => new ChannelNormalization(OperationKind.GroupNormalization, 0, Epsilon));
        Assert.Throws<InvalidDataException>(() => new ChannelNormalization(OperationKind.InstanceNormalization, 2, Epsilon));
    }

    private static NodeProto Node(int groups)
    {
        var node = new NodeProto
        {
            OpType = groups == 0 ? "InstanceNormalization" : "GroupNormalization",
            Input = { "input", "scale", "bias" }, Output = { "output" },
            Attribute = { new AttributeProto { Name = "epsilon", Type = AttributeType.Float, F = Epsilon } }
        };
        if (groups > 0) node.Attribute.Add(new AttributeProto { Name = "num_groups", Type = AttributeType.Int, I = groups });
        return node;
    }

    private static AtenArguments Arguments(int groups, bool statistics = true) => groups == 0
        ? new(new AtenFlag("use_input_stats", statistics), new AtenNumber("momentum", .1),
            new AtenNumber("eps", Epsilon), new AtenFlag("cudnn_enabled", false))
        : new(new AtenInteger("num_groups", groups), new AtenNumber("eps", Epsilon));

    internal static (Region Program, byte[][] Inputs, float[] Expected) Sample(int groups, int opset)
    {
        var onnx = Assert.IsType<ChannelNormalization>(OnnxOperations.Normalize(Node(groups), opset, 4));
        var aten = AtenOperations.Resolve(groups == 0 ? "instance_norm" : "group_norm", "")!;
        Assert.Equal(onnx, AtenOperations.Bind(aten, Specs, Arguments(groups)));
        var program = new Region(Specs, [new(onnx, [0, 1, 2])], [3], 4096);
        // Two samples, unequal scale and bias within each group, and one constant plane.
        float[] x = [.. Enumerable.Range(0, 48).Select(i => i < 6 ? 3f : (i * 13 % 31 - 17) / 4f)];
        float[] weight = [1.25f, -.5f, .25f, 2];
        float[] bias = [.125f, -.25f, -.375f, 0];
        int width = 24 / (groups == 0 ? 4 : groups);
        var expected = new float[x.Length];
        for (int first = 0; first < x.Length; first += width)
        {
            double mean = 0, squares = 0;
            for (int j = 0; j < width; ++j)
            {
                double delta = x[first + j] - mean;
                mean += delta / (j + 1);
                squares += delta * (x[first + j] - mean);
            }
            for (int j = first; j < first + width; ++j)
            {
                int c = j / 6 % 4;
                expected[j] = (float)((x[j] - mean) / Math.Sqrt(squares / width + Epsilon) * weight[c] + bias[c]);
            }
        }
        static byte[] Bytes(float[] array) => MemoryMarshal.AsBytes(array.AsSpan()).ToArray();
        return (program, [Bytes(x), Bytes(weight), Bytes(bias)], expected);
    }

    internal static void Compare(float[] expected, byte[] result, float tolerance)
    {
        var actual = MemoryMarshal.Cast<byte, float>(result);
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < actual.Length; i++)
            Assert.InRange(Math.Abs(actual[i] - expected[i]), 0, tolerance * (1 + Math.Abs(expected[i])));
    }
}
