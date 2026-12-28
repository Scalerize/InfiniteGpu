using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class CommonBindingTests
{
    private const int Budget = 2 << 20;

    [Fact]
    public void RebuildsOneProgramForEachShapePreservingPortNamesAndRepeatedOperands()
    {
        var model = Model("two");
        var graph = model.Graph;
        graph.Input.Add(Tensor("t1", 1, "n", "n"));
        graph.Output.Add(Tensor("t0", 1, "n", "n"));
        graph.Output.Add(Tensor("positive", 1, "n", "n"));
        graph.Node.Add(Op("MatMul", ["t1", "t1"], "t0"));
        graph.Node.Add(Op("Relu", ["t0"], "positive"));
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true);
        byte[]? previous = null;
        foreach (int side in new[] { 2, 4, 3 })
        {
            NamedOnnxValue[] feeds = [Input<float>("t1", Enumerable.Range(0, side * side)
                .Select(i => (float)(i % 7 - 5)).ToArray(), side, side)];
            admission.Verify(feeds, default);
            var active = Assert.IsType<byte[]>(admission.CommonModel);
            var body = ModelProto.Parser.ParseFrom(active).Graph;
            Assert.NotSame(previous, active);
            Assert.Equal(new[] { "t1", "t1" }, body.Node[0].Input);
            Assert.Equal(new[] { "t0", "positive" }, body.Output.Select(x => x.Name));
            Assert.Equal(side, body.Input[0].Type.TensorType.Shape.Dim[0].DimValue);
            Assert.Equal(2L * side * side * side, admission.Arithmetic.MatMul);
            EqualResults(source, active, feeds);
            admission.Verify(feeds, default);
            Assert.Same(active, admission.CommonModel);
            previous = active;
        }
        Assert.Equal(source, admission.Executable);
        Assert.Equal(source, model.ToByteArray());
    }

    [Fact]
    public void AParameterFirstUsedAfterAnActivationRemainsAnInitializer()
    {
        var model = Model("weighted");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 1, 1, 3, 3));
        graph.Output.Add(Tensor("y", 1, 1, 1, 2, 2));
        graph.Initializer.Add(new TensorProto { Name = "t0", DataType = 1, Dims = { 1, 1, 2, 2 },
            FloatData = { 1f, 0, 0, -1f } });
        graph.Initializer.Add(new TensorProto { Name = "t1", DataType = 1, Dims = { 1 }, FloatData = { .5f } });
        graph.Node.Add(Op("Relu", ["x"], "__ig_region_0"));
        graph.Node.Add(Op("Conv", ["__ig_region_0", "t0", "t1"], "y"));
        byte[] original = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input<float>("x", [1f, -2f, 2f, 4f, 0, -3f, 1f, -1f, .5f], 1, 1, 3, 3)];
        var admission = new ExecutionAdmission(original, Budget, Budget, default);
        admission.Verify(feeds, default);
        var shared = Assert.IsType<byte[]>(admission.CommonModel);
        var emitted = ModelProto.Parser.ParseFrom(shared).Graph;
        Assert.Equal("x", Assert.Single(emitted.Input).Name);
        Assert.Equal(graph.Initializer.ToArray(), emitted.Initializer.ToArray());
        Assert.Equal(graph.Node[1].Input.ToArray(), emitted.Node[1].Input.ToArray());
        EqualResults(original, shared, feeds);
    }

    [Fact]
    public void AnOptionalLoweringCannotConsumeTheNativeGraphsOnlyRemainingBytes()
    {
        var model = Model("scalar");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 2));
        graph.Output.Add(Tensor("y", 1, 2));
        graph.Node.Add(Op("Relu", ["x"], "y"));
        byte[] original = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input<float>("x", [-2f, 7f], 2)];
        var large = new ExecutionAdmission(original, Budget, Budget, default);
        long peak = large.Verify(feeds, default);
        var emitted = Assert.IsType<byte[]>(large.CommonModel);
        Assert.True(large.Operations >= 2);
        // Binary search for the smallest valid native budget. A replacement must
        // fit in addition to the already resident, validated original program.
        long low = 2 * original.Length;
        while (low < peak)
        {
            long memory = low + (peak - low) / 2;
            try
            {
                var trial = new ExecutionAdmission(original, memory, Budget, default);
                trial.Verify(feeds, default);
                peak = memory;
            }
            catch (Exception error) when (error is InvalidDataException or InsufficientMemoryException)
            {
                low = memory + 1;
            }
        }
        var tight = new ExecutionAdmission(original, low, Budget, default);
        Assert.True(tight.Verify(feeds, default) <= low);
        Assert.Null(tight.CommonModel);
        Assert.Equal(original, tight.Executable);
        Assert.NotEmpty(emitted);
    }

    [Fact]
    public void CenteredCropAndPaddingShareATensorPaddingWithNegativeUnsortedAxes()
    {
        var model = Model("centered");
        model.OpsetImport[0].Version = 18;
        var graph = model.Graph;
        graph.Input.Add(Tensor("images", 1, 2, 6, 9));
        graph.Output.Add(Tensor("features", 1, 2, 3, 12));
        graph.Initializer.Add(new TensorProto { Name = "shape", DataType = 7, Dims = { 2 }, Int64Data = { 12, 3 } });
        var node = Op("CenterCropPad", ["images", "shape"], "features");
        node.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints,
            Ints = { -1, 1 } });
        graph.Node.Add(node);
        var original = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input<float>("images", Enumerable.Range(1, 108).Select(i => (float)i).ToArray(), 2, 6, 9)];
        var admission = new ExecutionAdmission(original, Budget, Budget, default, prepareDirectMl: true);
        admission.Verify(feeds, default);
        var shared = Assert.IsType<byte[]>(admission.CommonModel);
        var body = ModelProto.Parser.ParseFrom(shared).Graph;
        Assert.Equal("Pad", Assert.Single(body.Node).OpType);
        Assert.Equal("images", Assert.Single(body.Input).Name);
        EqualResults(original, shared, feeds);
        var direct = Assert.IsType<byte[]>(admission.DirectMlModel);
        Assert.Equal(new[] { "Slice", "Pad" }, ModelProto.Parser.ParseFrom(direct).Graph.Node.Select(n => n.OpType));
        EqualResults(original, direct, feeds);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(18)]
    public void EmptySequencePreservesTheSliceEveryTimeInputsChange(int opset)
    {
        var model = Model("prefix");
        model.OpsetImport[0].Version = opset;
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 3, 2));
        graph.Input.Add(Tensor("lengths", 7, 2));
        graph.Output.Add(Tensor("out", 1, 3, 2));
        graph.Node.Add(Op("ReverseSequence", ["data", "lengths"], "out"));
        var guarded = PortableKernels.Lower(model, default);
        Assert.Same(guarded, PortableKernels.Lower(guarded, default));
        Assert.Single(guarded.Graph.Node, n => n.OpType == "Where");
        var graphSize = guarded.CalculateSize();
        var admission = new ExecutionAdmission(guarded.ToByteArray(), Budget, Budget, default);
        Assert.Equal(graphSize, admission.Executable.Length);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        foreach (bool first in new[] { true, false })
        {
            long[] lengths = first ? [0L, 3] : [2L, 0];
            float[] expected = first ? [1f, 6, 3, 4, 5, 2] : [3f, 2, 1, 4, 5, 6];
            NamedOnnxValue[] feeds = [Input<float>("data", [1f, 2, 3, 4, 5, 6], 3, 2), Input<long>("lengths", lengths, 2)];
            var plan = new OnnxGraph(model, TensorLayout.ReadInputs(feeds), new OnnxWeights(null), default);
            Assert.Equal(2, plan.CanCut.Count(x => x));
            admission.Verify(feeds, default);
            using var result = session.Run(feeds);
            Assert.Equal(expected, Assert.Single(result).AsTensor<float>().ToArray());
        }
    }

    private static void EqualResults(byte[] original, byte[] model, NamedOnnxValue[] feeds)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var baseline = new InferenceSession(original, options);
        using var expected = baseline.Run(feeds);
        using var replacement = new InferenceSession(model, options);
        using var actual = replacement.Run(feeds);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var value in expected)
        {
            var output = actual.Single(x => x.Name == value.Name).AsTensor<float>();
            Assert.Equal(value.AsTensor<float>().Dimensions.ToArray(), output.Dimensions.ToArray());
            Assert.Equal(value.AsTensor<float>().ToArray(), output.ToArray());
        }
    }
}
