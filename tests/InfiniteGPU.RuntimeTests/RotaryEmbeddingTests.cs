using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class RotaryEmbeddingTests
{
    [Fact]
    public void FusedSourceAndPortableGraphAgreeOnEveryLayout()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        int variants = 0;
        foreach (var combination in RotationCase.Cases())
        {
            variants++;
            var probe = new CalibrationProbe(new(OperationKind.RotaryEmbedding, ScalarType.Float32)
                { Rotation = combination }, 7);
            var program = probe.Program;
            var (data, expected) = probe.Data(1);
            var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            original.Graph.Node.Clear();
            original.OpsetImport[0].Version = 23;
            var node = new NodeProto { OpType = "RotaryEmbedding", Output = { original.Graph.Output[0].Name } };
            foreach (var input in original.Graph.Input) node.Input.Add(input.Name);
            original.Graph.Node.Add(node);
            if (combination.Packed) node.Attribute.Add(Field("num_heads", 2));
            if (combination.Interleaved) node.Attribute.Add(Field("interleaved", 1));
            if (combination.Partial) node.Attribute.Add(Field("rotary_embedding_dim", 4));
            var rotation = Assert.IsType<RotaryEmbedding>(OnnxOperations.Normalize(node, 23, combination.Packed ? 3 : 4));
            Assert.Equal(program.Steps[0].Operation, rotation);
            Assert.Equal(combination, ProbeKind.Of(program, program.Steps[0]).Rotation);
            var reference = OnnxRevisionTests.RunOriginal(original, program, data, options);
            var observed = Assert.Single(runtime.Execute(program, data, default, default).Tensors);
            var values = MemoryMarshal.Cast<byte, float>(expected);
            var raw = MemoryMarshal.Cast<byte, float>(reference);
            var actual = MemoryMarshal.Cast<byte, float>(observed);
            Assert.Equal(values.Length, actual.Length);
            for (int i = 0; i < values.Length; i++)
            {
                Assert.True(values[i] == actual[i], $"{combination} value {i} (portable)");
                Assert.True(values[i] == raw[i], $"{combination} value {i} (source)");
            }
        }
        Assert.Equal(16, variants);
    }

    [Fact]
    public void BatchSpecificPositionsAndInterleavedSuffixesArePreserved()
    {
        var op = new RotaryEmbedding(true, true, channels: 4, heads: 1);
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 1, 6]), new(ScalarType.Float32, [2, 2]),
            new(ScalarType.Float32, [2, 2]), new(ScalarType.Int64, [2, 1])];
        Region Make(long budget) => new(inputs, [new(op, [0, 1, 2, 3])], [4], budget);
        var region = Make(1024);
        Assert.Throws<InvalidDataException>(() => Make(region.TensorBytes - 1));
        byte[][] data = [Bytes(2, 3, 5, 7, 11, 13, 17, 19, 23, 29, 31, 37),
            Bytes(.5f, .25f, -.5f, -.25f), Bytes(2, 3, -2, -3), Positions(1, 0)];
        var actual = Assert.Single(new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors);
        Assert.Equal(Bytes(5, -5.5f, 19.75f, -16.75f, 11, 13, -29.5f, 43.5f, -81.25f, 76.25f, 31, 37), actual);
        foreach (long invalid in new long[] { -1, 2, long.MinValue, long.MaxValue })
        {
            data[3] = Positions(0, invalid);
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs(data, default));
        }
        data[3] = Positions(0);
        Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs(data, default));
    }

    [Fact]
    public void NoAmbiguousHeadsRotationsOrCaches()
    {
        var node = new NodeProto { OpType = "RotaryEmbedding", Input = { "tokens", "cos", "sin", "" }, Output = { "y" } };
        Assert.Null(OnnxOperations.Normalize(node, 22, 4));
        Assert.Null(OnnxOperations.Normalize(node, 23, 2));
        Assert.Null(OnnxOperations.Normalize(node, 23, 3));
        Assert.Equal(new RotaryEmbedding(), OnnxOperations.Normalize(node, 23, 4));
        foreach (var attribute in new[] { Field("interleaved", 2), Field("rotary_embedding_dim", -1),
                     Field("rotary_embedding_dim", 3), Field("num_heads", 0), Field("num_heads", long.MaxValue) })
        {
            node.Attribute.Clear();
            node.Attribute.Add(attribute);
            Assert.Null(OnnxOperations.Normalize(node, 23, 4));
        }
        var packed = new RotaryEmbedding(heads: 2);
        Assert.Throws<InvalidDataException>(() => packed.Resolve([1, 2, 7], [1, 2, 2], [1, 2, 2]));
        Assert.Throws<InvalidDataException>(() => packed.Resolve([1, 2, 6], [1, 2, 2], [1, 2, 2]));
        Assert.Throws<InvalidDataException>(() => packed.Resolve([1, 2, 8], [1, 1, 2], [1, 1, 2]));
        Assert.Throws<InvalidDataException>(() => packed.Resolve([1, 2, 8], [1, 2, 2], [1, 2, 3]));
        Assert.Throws<InvalidDataException>(() => packed.Resolve([1, 2, 8], [2, 2], [2, 2], [1, 2]));
        var indexed = new RotaryEmbedding(true);
        Assert.Throws<InvalidDataException>(() => indexed.Resolve([1, 2, 3, 4], [3, 2], [3, 2], [3, 1]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(indexed,
            [new(ScalarType.Float32, [1, 2, 3, 4]), new(ScalarType.Float32, [3, 2]),
                new(ScalarType.Float32, [3, 2]), new(ScalarType.Float32, [1, 3])]));
    }

    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Positions(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static AttributeProto Field(string name, long value) => new() { Name = name, Type = AttributeKind.Int, I = value };
}
