using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class BoundedShapeTests
{
    private static AttributeProto Axis(long value) =>
        new() { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = value };

    private static OnnxGraph Analyze(ModelProto model, NamedOnnxValue[] data) =>
        new(model, TensorLayout.ReadInputs(data), new OnnxWeights(null), default);

    private static void Range(TensorEdge edge, long[] low, long[] high)
    {
        Assert.Equal(low, edge.Layout.LowerDimensions);
        Assert.Equal(high, edge.Layout.Dimensions);
        var axes = Assert.IsType<ValueShape>(((IProgramValue)edge).Shape).Axes;
        for (int i = 0; i < low.Length; i++)
        {
            Assert.Equal(low[i] != high[i], edge.Layout.IsVariable(i));
            Assert.Equal(low[i] != high[i], axes[i].Symbol != null);
        }
        Assert.Equal(TensorLayout.Bytes(edge.Layout.ElementType, TensorLayout.Elements(high)), edge.Bytes);
    }

    private static ModelProto Filter()
    {
        var model = Model("coordinates");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 3, 4));
        graph.Node.Add(Op("NonZero", ["data"], "locations"));
        graph.Node.Add(Op("Transpose", ["locations"], "rows"));
        graph.Node.Add(Op("GatherND", ["data", "rows"], "chosen"));
        graph.Node.Add(Op("Abs", ["chosen"], "output"));
        graph.Output.Add(Tensor("output", 1, "found"));
        return model;
    }

    [Fact]
    public void SameCompiledStagesAcceptEmptySparseAndFullCoordinateLists()
    {
        var model = Filter();
        var source = model.ToByteArray();
        static NamedOnnxValue[] Data(float[] values) => [Input("data", values, 3, 4)];
        var zero = Data(new float[12]);
        var graph = Analyze(model, zero);
        Range(graph["locations"], [2, 0], [2, 12]);
        Range(graph["rows"], [0, 2], [12, 2]);
        Range(graph["chosen"], [0], [12]);
        Assert.True(graph.Nodes[0].ExtraMemory >= 2 * 12 * sizeof(long));
        var stages = Compiler.Compile(source, zero, 1 << 20, 4);
        Assert.Equal(4, stages.Count);
        foreach (var values in new[]
        {
            new float[12], new float[] { 0, -2, 0, 0, 1, 0, 0, -3, 0, 4, 0, 0 },
            Enumerable.Range(-12, 12).Select(i => (float)i).ToArray()
        })
        {
            var result = Inference.Compare(source, stages, Data(values))["output"].AsTensor<float>();
            Assert.Equal(values.Where(v => v != 0).Select(MathF.Abs).ToArray(), result.ToArray());
        }
    }

    [Fact]
    public void ZeroIsAValidSizeButNoCapacityEstimateCanBeSubstitutedForAValue()
    {
        var model = Filter();
        var graph = model.Graph;
        graph.Node.Add(Op("Shape", ["rows"], "extent"));
        graph.Node.Add(Op("Size", ["rows"], "size"));
        graph.Output.Add(Tensor("extent", 7, 2));
        graph.Output.Add(Tensor("size", 7));
        NamedOnnxValue[] data = [Input("data", new float[12], 3, 4)];
        var plan = Analyze(model, data);
        Assert.Null(plan["extent"].Layout.Integers);
        Assert.Null(plan["size"].Layout.Integers);
        var source = model.ToByteArray();
        var stages = Compiler.Compile(source, data, 1 << 20, 3);
        var result = Inference.Compare(source, stages, data);
        Assert.Equal([0L, 2], result["extent"].AsTensor<long>().ToArray());
        Assert.Equal(0L, Assert.Single(result["size"].AsTensor<long>().ToArray()));
        graph.Output[0] = Tensor("output", 1, 12);
        Assert.Throws<ArgumentException>(() => Analyze(model, data));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UniquePreservesTheInverseMapLength(bool perRow)
    {
        var model = Model("deduplication");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 7, 4, 2));
        var unique = Op("Unique", ["data"], "values", "positions", "index", "occurrences");
        if (perRow) unique.Attribute.Add(Axis(-2));
        graph.Node.Add(unique);
        var gather = Op("Gather", ["values", "index"], "restored");
        graph.Node.Add(gather);
        graph.Output.Add(Tensor("restored", 7, perRow ? [4, 2] : [8]));
        graph.Output.Add(Tensor("positions", 7, "distinct"));
        graph.Output.Add(Tensor("occurrences", 7, "distinct"));
        var rows = new long[] { 0, 1, 4, 5, 0, 1, 0, 1 };
        NamedOnnxValue[] data = [Input("data", rows, 4, 2)];
        var analysis = Analyze(model, data);
        long width = perRow ? 4 : 8;
        Range(analysis["index"], [width], [width]);
        Range(analysis["values"], perRow ? [0, 2] : [0], perRow ? [4, 2] : [8]);
        Range(analysis["occurrences"], [0], [width]);
        Assert.True(analysis.Nodes[0].ExtraMemory >= 256 * width);
        byte[] source = model.ToByteArray();
        var stages = Compiler.Compile(source, data, 1 << 20, 2);
        Assert.Equal(2, stages.Count);
        var result = Inference.Compare(source, stages, data);
        Assert.Equal(rows, result["restored"].AsTensor<long>().ToArray());
        Assert.Equal(perRow ? [3L, 1] : [3L, 3, 1, 1], result["occurrences"].AsTensor<long>().ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompressClampsToTheSmallerLengthAndKeepsMaskContentsPrivate(bool rows)
    {
        var model = Model("mask");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, 4, 3));
        graph.Input.Add(Tensor("mask", 9, 6));
        var filter = Op("Compress", ["data", "mask"], "filtered");
        if (rows) filter.Attribute.Add(Axis(0));
        graph.Node.Add(filter);
        graph.Node.Add(Op("Neg", ["filtered"], "output"));
        graph.Output.Add(Tensor("output", 1, rows ? ["selected", 3] : ["selected"]));
        var samples = Input("data", Enumerable.Range(1, 12).Select(i => (float)i).ToArray(), 4, 3);
        NamedOnnxValue[] data = [samples, Input("mask", new[] { true, false, false, true, true, true }, 6)];
        var analysis = Analyze(model, data);
        Range(analysis["filtered"], rows ? [0, 3] : [0], rows ? [4, 3] : [6]);
        byte[] source = model.ToByteArray();
        var stages = Compiler.Compile(source, data, 1 << 20, 2);
        var result = Inference.Compare(source, stages, data);
        Assert.Equal(rows ? [-1f, -2, -3, -10, -11, -12] : [-1f, -4, -5, -6], result["output"].AsTensor<float>().ToArray());
        var empty = Inference.Compare(source, stages, [samples, Input("mask", new bool[6], 6)]);
        Assert.Empty(empty["output"].AsTensor<float>().ToArray());
    }

    private static ModelProto Detections()
    {
        var model = Model("detections");
        var graph = model.Graph;
        graph.Input.Add(Tensor("boxes", 1, 1, 4, 4));
        graph.Input.Add(Tensor("scores", 1, 1, 2, 4));
        graph.Input.Add(Tensor("limit", 7));
        graph.Node.Add(Op("NonMaxSuppression", ["boxes", "scores", "limit"], "indices"));
        graph.Node.Add(Op("Transpose", ["indices"], "result"));
        graph.Output.Add(Tensor("result", 7, 3, "kept"));
        return model;
    }

    private static NamedOnnxValue[] DetectionData(long maximum) =>
    [
        Input("boxes", new float[] { 0, 0, 1, 1, 0, 0, 1, 1, 3, 3, 5, 5, 7, 7, 9, 9 }, 1, 4, 4),
        Input("scores", new float[] { .9f, .8f, .7f, .6f, .5f, .4f, .3f, .1f }, 1, 2, 4),
        Input("limit", new[] { maximum })
    ];

    [Fact]
    public void BoxBoundUsesClassesAndLimitAndIsRecomputedForEachNewScalar()
    {
        var model = Detections();
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, 1L << 22, 1 << 20, default);
        var minimum = admission.Verify(DetectionData(0), default);
        Assert.True(admission.Verify(DetectionData(4), default) > minimum);
        Assert.Equal(minimum, admission.Verify(DetectionData(0), default));
        foreach (var limit in new[] { 0, 1, 2, 4, 50 })
        {
            var data = DetectionData(limit);
            var analysis = Analyze(model, data);
            Range(analysis["result"], [3, 0], [3, 2 * Math.Min(limit, 4)]);
            var stages = Compiler.Compile(source, data, 1 << 20, 2);
            var result = Inference.Compare(source, stages, data)["result"].AsTensor<long>();
            Assert.Equal([3, 2 * Math.Min(limit, 3)], result.Dimensions.ToArray());
        }
    }

    [Fact]
    public void DataDependentShapesDoNotRelaxRanksOrEnableImplicitSqueezing()
    {
        var source = Filter();
        var graph = source.Graph;
        graph.Node.Add(Op("Squeeze", ["output"], "maybe"));
        graph.Output.Add(Tensor("maybe", 1, "n"));
        NamedOnnxValue[] data = [Input("data", new float[12], 3, 4)];
        Assert.Throws<NotSupportedException>(() => Analyze(source, data));

        var size = Op("Shape", ["rows"], "coordinate_width");
        size.Attribute.Add(new AttributeProto { Name = "start", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        graph.Node[^1] = size;
        graph.Output[^1] = Tensor("coordinate_width", 7, 1);
        Assert.Equal([2L], Assert.IsType<long[]>(Analyze(source, data)["coordinate_width"].Layout.Integers));
    }

    [Fact]
    public void BoundsSurviveASliceThatCanBeLongerForAnIntermediateInput()
    {
        var model = Filter();
        var graph = model.Graph;
        graph.Initializer.Add(new TensorProto { Name = "start", DataType = 7, Int64Data = { -3 }, Dims = { 1 } });
        graph.Initializer.Add(new TensorProto { Name = "stop", DataType = 7, Int64Data = { 5 }, Dims = { 1 } });
        graph.Node.Add(Op("Slice", ["output", "start", "stop"], "tail"));
        graph.Output.Add(Tensor("tail", 1, "taken"));
        var actual = new float[] { 1, 2, 3, 4, 5, 0, 0, 0, 0, 0, 0, 0 };
        NamedOnnxValue[] data = [Input("data", actual, 3, 4)];
        var interval = Analyze(model, data)["tail"];
        Range(interval, [0], [12]);
        var source = model.ToByteArray();
        var stages = Compiler.Compile(source, data, 1 << 20, 3);
        var result = Inference.Compare(source, stages, data);
        Assert.Equal([3f, 4, 5], result["tail"].AsTensor<float>().ToArray());
    }

    [Fact]
    public void RefuseBeforeRunningIfTheLargestPossibleAnswerExceedsTheWireContract()
    {
        var model = Filter();
        model.Graph.Output.Add(Tensor("locations", 7, 2, "found"));
        var admission = new ExecutionAdmission(model.ToByteArray(), 1L << 22, 128, default);
        Assert.Throws<InsufficientMemoryException>(() => admission.Verify([Input("data", new float[12], 3, 4)], default));
    }
}
