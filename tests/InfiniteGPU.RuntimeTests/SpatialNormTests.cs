using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SpatialNormTests
{
    [Fact]
    public void AllSupportedRevisionsMatchTheSourceGraphAndAnIndependentReference()
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var catalog = LibrarySchemas.Standard;
        int configurations = 0, revisions = 0;
        foreach (var key in ProbeKind.All().Where(p => SpatialNormProbe.Supports(p.Operation)))
        {
            var probe = new CalibrationProbe(key, 13);
            var (data, expected) = probe.Data(193);
            var program = probe.Program;
            var step = Assert.Single(program.Steps);
            Assert.Equal(key, ProbeKind.Of(program, step));
            var original = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default));
            var node = Source(original, step.Operation);
            foreach (var schema in catalog.EnumerateSignatures().Where(s => OnnxOperations.Kind(s) == key.Operation))
            {
                int revision = schema.Since!.Value;
                int version = Math.Max(OnnxOperations.MinimumOpset, revision);
                original.OpsetImport.Single().Version = version;
                var source = node;
                if (EarlyOperatorTests.IsEarlier(schema))
                {
                    // In revision 1 the order was a floating-point attribute. Send the original
                    // contract to the adapter and the matching integer order to the native oracle.
                    source = node.Clone();
                    var order = Assert.Single(source.Attribute, a => a.Name == "p");
                    order.Type = AttributeProto.Types.AttributeType.Float;
                    order.F = order.I;
                    order.ClearI();
                }
                schema.CheckCall(source.Input, source.Output, source.Attribute.Select(a => a.Name));
                var operation = OnnxOperations.Normalize(source, revision, 4);
                Assert.True(operation != null, $"Missing {schema.Name}@{schema.Since} p={key.NormOrder} in {node}");
                var rebound = new TensorRegion([program.Values[0]], [new(operation, [0])], [1], 1 << 20);
                var actual = Assert.Single(runtime.Execute(rebound, data, default, default).Tensors);
                string origin = $"{schema.Name}@{schema.Since} p={key.NormOrder}";
                Compare(origin, expected, actual);
                SelectNativeFp32Version(original, key.Operation);
                Compare(origin, OnnxRevisionTests.RunOriginal(original, program, data, options), actual);
                configurations++;
                if (key.NormOrder is 0 or 1) revisions++;
            }
        }
        Assert.Equal(14, revisions);
        Assert.Equal(72, configurations);
    }

    // The pinned CPU table omits two revision-22 FP32 kernels. The adapter was bound at the
    // requested revision above. Only the independent native comparison uses the preceding kernel.
    internal static void SelectNativeFp32Version(ModelProto model, OperationKind kind)
    {
        if (model.OpsetImport.Single().Version == 22 &&
            kind is OperationKind.GlobalLpPool or OperationKind.LpNormalization)
            model.OpsetImport.Single().Version = 18;
    }

    internal static NodeProto Source(ModelProto graph, PortableOperation operation)
    {
        if (operation is not (LpNormalization or GlobalLpPooling or MeanVarianceNormalization))
            return Assert.Single(graph.Graph.Node);
        var original = new NodeProto { OpType = operation.Kind.ToString(), Input = { RegionModel.Name(0) },
            Output = { RegionModel.Name(1) } };
        if (operation is MeanVarianceNormalization centered)
            original.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { centered.Axes } });
        else
        {
            original.Attribute.Add(new AttributeProto { Name = "p", Type = AttributeProto.Types.AttributeType.Int,
                I = SpatialNormProbe.Order(operation) });
            if (operation is LpNormalization norm)
                original.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int,
                    I = norm.Axis });
        }
        graph.Graph.Node.Clear();
        graph.Graph.Node.Add(original);
        return original;
    }

    internal static void Compare(string origin, byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        var reference = MemoryMarshal.Cast<byte, float>(expected);
        var result = MemoryMarshal.Cast<byte, float>(actual);
        for (int i = 0; i < reference.Length; i++)
            Assert.True(Math.Abs(result[i] - reference[i]) <= 1e-5 + 2e-5 * Math.Abs(reference[i]),
                $"{origin} [{i}] expected {reference[i]}, got {result[i]}.");
    }

    [Fact]
    public void DifferentRanksAndNonContiguousReductionAxesRetainTheirMeaning()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Check(new MeanVarianceNormalization([-3, -1]), [2, 2, 2],
            [3, 5, 6, 6, 3, 5, 6, 6], [-1, 1, 0, 0, -1, 1, 0, 0]);
        Check(new LpNormalization(-2, 1), [2, 3], [3, 0, 0, -1, 0, 4], [.75f, 0, 0, -.25f, 0, 1]);
        Check(new LpPooling([2], [2], [], [2], 2), [1, 1, 5], [3, 0, 4, 0, -3], [5, 5]);
        Check(new LpPooling([2], [1], [1, 0], [], 1), [1, 1, 3], [4, -7, 2], [4, 11, 9]);
        Check(new GlobalLpPooling(2), [1, 2, 1, 1, 2], [3, -4, 0, 0], [5, 0]);

        void Check(PortableOperation operation, long[] shape, float[] input, float[] expected)
        {
            var program = new TensorRegion([new(ScalarType.Float32, shape)], [new(operation, [0])], [1], 8192);
            var result = runtime.Execute(program, [MemoryMarshal.AsBytes(input.AsSpan()).ToArray()], default, default);
            Compare(operation.Kind.ToString(), MemoryMarshal.AsBytes(expected.AsSpan()).ToArray(), Assert.Single(result.Tensors));
        }
    }

    [Fact]
    public void UnsupportedOrMalformedCallsCannotBeSilentlyReinterpreted()
    {
        var node = new NodeProto { OpType = "LpNormalization", Input = { "x" }, Output = { "y" } };
        var p = new AttributeProto { Name = "p", Type = AttributeProto.Types.AttributeType.Int, I = 3 };
        node.Attribute.Add(p);
        Assert.Null(OnnxOperations.Normalize(node, 22, 2));
        p.I = 1;
        Assert.NotNull(OnnxOperations.Normalize(node, 22, 2));
        node.Attribute.Add(p.Clone());
        Assert.Null(OnnxOperations.Normalize(node, 22, 2));
        node.Attribute.Clear();
        node.OpType = "MeanVarianceNormalization";
        Assert.Null(OnnxOperations.Normalize(node, 13, 3));
        node.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
            Ints = { 1, -3 } });
        Assert.Null(OnnxOperations.Normalize(node, 13, 4));
        node.Attribute.Clear();
        node.OpType = "LpPool";
        node.Attribute.Add(new AttributeProto { Name = "kernel_shape", Type = AttributeProto.Types.AttributeType.Ints,
            Ints = { 2 } });
        node.Attribute.Add(new AttributeProto { Name = "dilations", Type = AttributeProto.Types.AttributeType.Ints,
            Ints = { 1 } });
        Assert.Null(OnnxOperations.Normalize(node, 11, 3));
        Assert.NotNull(OnnxOperations.Normalize(node, 18, 3));
        node.Attribute.Clear();
        node.OpType = "LRN";
        Assert.Null(OnnxOperations.Normalize(node, 13, 4));
        Assert.Throws<InvalidDataException>(() => new LocalResponseNormalization(2));
        Assert.Throws<InvalidDataException>(() => new LocalResponseNormalization(3, bias: float.NaN));
        var input = new TensorSpec(ScalarType.Float32, [1, 2, 3, 4]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new LocalResponseNormalization(3), [input]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new LpNormalization(-5), [input]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new MeanVarianceNormalization([1, -3]), [input]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new GlobalLpPooling(), [new(ScalarType.Int64, [2, 3, 4])]));
        Assert.Throws<InvalidDataException>(() => new TensorRegion([input],
            [new(new MeanVarianceNormalization([1]), [0])], [1], 3 * input.Bytes));
    }
}
