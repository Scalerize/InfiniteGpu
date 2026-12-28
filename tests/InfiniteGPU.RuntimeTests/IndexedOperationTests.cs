using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class IndexedOperationTests
{
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);
    private static readonly float[] Data = [1, 2, 3, 4, 5, 6];
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Indices(params long[] indices) => MemoryMarshal.AsBytes(indices.AsSpan()).ToArray();

    [Fact]
    public void EveryActiveRevisionMatchesItsSourceGraph()
    {
        int compared = 0;
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures().Where(s => s.Domain == "" &&
            s.Name is "GatherND" or "ScatterND" or "Scatter" or "ScatterElements"))
        {
            int opset = schema.Since!.Value;
            bool gather = schema.Name == "GatherND";
            bool elements = schema.Name is "Scatter" or "ScatterElements";
            var node = new NodeProto { OpType = schema.Name, Input = { "t0", "t1" }, Output = { gather ? "t2" : "t3" } };
            if (!gather) node.Input.Add("t2");
            if (elements) node.Attribute.Add(Integer("axis", 1));
            if (schema.Deprecated)
            {
                Assert.Null(OnnxOperations.Normalize(node, opset, 2));
                continue;
            }

            var operation = Assert.IsType<IndexedOperation>(OnnxOperations.Normalize(node, opset, 2));
            var specs = new List<TensorSpec> { new(ScalarType.Float32, [2, 3]), new(ScalarType.Int64, [2, 1]) };
            var arguments = new List<byte[]> { Floats(Data), Indices(1, 0) };
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor("t0", new DenseTensor<float>(Data.ToArray(), [2, 3])),
                NamedOnnxValue.CreateFromTensor("t1", new DenseTensor<long>(new long[] { 1, 0 }, [2, 1]))
            };
            if (!gather)
            {
                float[] updates = elements ? [9, 7] : [9, 8, 7, 6, 5, 4];
                specs.Add(new(ScalarType.Float32, [2, updates.Length / 2]));
                arguments.Add(Floats(updates));
                inputs.Add(NamedOnnxValue.CreateFromTensor("t2", new DenseTensor<float>(updates, [2, updates.Length / 2])));
            }
            var program = new Region(specs, [new(operation, [.. Enumerable.Range(0, specs.Count)])], [specs.Count], 512);
            var source = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            source.OpsetImport[0].Version = opset;
            source.Graph.Node[0] = node;
            using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
            using var session = new InferenceSession(source.ToByteArray(), options);
            using var native = session.Run(inputs);
            float[] expected = gather ? [4, 5, 6, 1, 2, 3] : elements ? [1, 9, 3, 7, 5, 6] : [6, 5, 4, 9, 8, 7];
            Assert.Equal(expected, native.Single().AsTensor<float>().ToArray());
            Assert.Equal(expected, Run(program, arguments));
            Assert.Equal(Floats(Data), arguments[0]);
            compared++;
        }
        Assert.Equal(12, compared);
    }

    [Fact]
    public void TupleIndicesSupportBatchAxesNegativeCoordinatesSlicesAndScalars()
    {
        var node = new NodeProto { OpType = "GatherND", Input = { "x", "indices" }, Output = { "y" },
            Attribute = { Integer("batch_dims", 1) } };
        Assert.Null(OnnxOperations.Normalize(node, 11, 2));
        var op = Assert.IsType<IndexedOperation>(OnnxOperations.Normalize(node, 12, 2));
        var batched = Gather(op, [2, 2, 1]);
        Assert.Equal(new long[] { 2, 2 }, batched.Values[^1].Dimensions.ToArray());
        Assert.Equal(new float[] { 3, 2, 4, 6 }, Run(batched, [Floats(Data), Indices(2, -2, 0, -1)]));
        var scalar = Gather(new(OperationKind.GatherND), [2]);
        Assert.Empty(scalar.Values[^1].Dimensions);
        Assert.Equal(4f, Assert.Single(Run(scalar, [Floats(Data), Indices(-1, -3)])));
        Assert.Throws<InvalidDataException>(() => Gather(op, [3, 2, 1]));
        Assert.Throws<InvalidDataException>(() => Gather(op, [2, 2, 2]));
        Assert.Throws<InvalidDataException>(() => Gather(op, [1]));
        Assert.Throws<InvalidDataException>(() => Gather(new(OperationKind.GatherND), []));
        foreach (long index in new[] { -3, 2, long.MinValue, long.MaxValue })
            Assert.Throws<InvalidDataException>(() => Run(scalar, [Floats(Data), Indices(index, 0)]));
    }

    [Theory]
    [InlineData("add", 16, 11f)]
    [InlineData("mul", 16, 40f)]
    [InlineData("min", 18, 2f)]
    [InlineData("max", 18, 5f)]
    public void RepeatedWritesRequireExplicitSupportedReduction(string reduction, int introduced, float expected)
    {
        foreach (bool elements in new[] { false, true })
        {
            var node = new NodeProto { OpType = elements ? "ScatterElements" : "ScatterND",
                Input = { "x", "i", "u" }, Output = { "y" } };
            var plain = Scatter(Assert.IsType<IndexedOperation>(OnnxOperations.Normalize(node, 13, 1)));
            byte[][] inputs = [Floats(1, 2, 3), Indices(1, -2), Floats(5, 4)];
            Assert.Throws<InvalidDataException>(() => Run(plain, inputs));
            node.Attribute.Add(new AttributeProto { Name = "reduction", Type = Attr.String, S = ByteString.CopyFromUtf8(reduction) });
            Assert.Null(OnnxOperations.Normalize(node, introduced - 1, 1));
            var program = Scatter(Assert.IsType<IndexedOperation>(OnnxOperations.Normalize(node, introduced, 1)));
            Assert.Equal(new float[] { 1, expected, 3 }, Run(program, inputs));
            Assert.Throws<InvalidDataException>(() => Run(program, [inputs[0], Indices(-4, 0), inputs[2]]));
            Assert.Equal(program.TensorBytes + 1, plain.TensorBytes);
            node.Attribute[0].S = ByteString.CopyFromUtf8("unknown");
            Assert.Null(OnnxOperations.Normalize(node, 18, 1));
        }
    }

    [Fact]
    public void ScatterChecksFullCoordinatesAndShapesInsteadOfSingleAxisValues()
    {
        var op = new IndexedOperation(OperationKind.ScatterElements, axis: -1);
        var region = new Region([new(ScalarType.Float32, [2, 3]), new(ScalarType.Int64, [2, 1]),
            new(ScalarType.Float32, [2, 1])], [new(op, [0, 1, 2])], [3], 512);
        Assert.Equal(new float[] { 1, 9, 3, 4, 8, 6 }, Run(region, [Floats(Data), Indices(1, 1), Floats(9, 8)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [region.Values[0], region.Values[1], region.Values[0]]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [region.Values[0], region.Values[2], region.Values[2]]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new IndexedOperation(OperationKind.ScatterND),
            [region.Values[0], region.Values[1], region.Values[2]]));
        Assert.Throws<InvalidDataException>(() => new IndexedOperation(OperationKind.GatherND, reduction: ScatterReduction.Add));
        Assert.Throws<InvalidDataException>(() => new IndexedOperation(OperationKind.ScatterND, axis: 1));
        Assert.Throws<InvalidDataException>(() => new IndexedOperation(OperationKind.ScatterElements, batchDimensions: 1));
    }

    private static Region Gather(IndexedOperation operation, long[] indices) =>
        new([new(ScalarType.Float32, [2, 3]), new(ScalarType.Int64, indices)], [new(operation, [0, 1])], [2], 512);

    private static Region Scatter(IndexedOperation operation) =>
        new([new(ScalarType.Float32, [3]), new(ScalarType.Int64, operation.Kind == OperationKind.ScatterND ?
            new long[] { 2, 1 } : [2]), new(ScalarType.Float32, [2])], [new(operation, [0, 1, 2])], [3], 512);

    private static AttributeProto Integer(string name, long value) => new() { Name = name, Type = Attr.Int, I = value };

    private static float[] Run(Region region, IReadOnlyList<byte[]> inputs) =>
        MemoryMarshal.Cast<byte, float>(Cpu.Execute(region, inputs, default, default).Tensors.Single()).ToArray();
}
