using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class SharedInputTests
{
    [Theory]
    [InlineData("NonZero")]
    [InlineData("Compress")]
    [InlineData("Unique")]
    [InlineData("NonMaxSuppression")]
    public void AReplicatedVariableLengthResultDoesNotJustifySplittingRows(string operation)
    {
        var model = Model("shared_filter");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "records", 4));
        graph.Input.Add(Tensor("boxes", 1, 1, 4, 4));
        graph.Output.Add(Tensor("y", 1, "records", 4));
        string[] names = ["boxes"];
        if (operation == "Compress")
        {
            graph.Initializer.Add(new TensorProto { Name = "mask", Dims = { 4 }, DataType = 9,
                Int32Data = { 1, 0, 0, 1 } });
            names = ["boxes", "mask"];
        }
        else if (operation == "NonMaxSuppression")
        {
            graph.Initializer.Add(new TensorProto { Name = "scores", Dims = { 1, 1, 4 }, DataType = 1,
                FloatData = { .8f, .9f, .6f, .1f } });
            graph.Initializer.Add(RecurrentRowTests.Integers("limit", [], 2));
            names = ["boxes", "scores", "limit"];
        }
        graph.Node.Add(Op(operation, names, "variable"));
        graph.Node.Add(Op("Size", ["variable"], "size"));
        var cast = Op("Cast", ["size"], "offset");
        cast.Attribute.Add(new AttributeProto { Name = "to", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
        graph.Node.Add(cast);
        graph.Node.Add(Op("Add", ["x", "offset"], "y"));
        var fixture = new SharedInputFixture(model, [
            Input("x", new float[20], 5, 4),
            Input("boxes", new float[] { 0, 0, 1, 1, 0, 0, 1, 1, 3, 3, 5, 5, 7, 7, 9, 9 }, 1, 4, 4)
        ]);
        Assert.Single(Plan(fixture, requested: 1));
        Assert.Throws<NotSupportedException>(() => Plan(fixture, batches: 2, requested: 1));
    }

    private static SharedInputFixture ArbitraryRows()
    {
        var fixture = SharedInputFixture.Create();
        var graph = fixture.Model.Graph;
        foreach (var port in graph.Input.Concat(graph.Output))
            foreach (var axis in port.Type.TensorType.Shape.Dim)
                if (axis.DimParam == "batch") axis.DimParam = "observations";
        return fixture;
    }

    [Fact]
    public void InferredRowsKeepTheBiasEvenWhenItsLengthCoincides()
    {
        var fixture = ArbitraryRows();
        var feeds = TensorLayout.ReadInputs(fixture.Inputs);
        var source = new OnnxGraph(fixture.Model, feeds, new OnnxWeights(null), default);
        var proof = MicroBatches.Inspect(source, feeds, true);
        Assert.Equal("observations", proof.Symbol);
        Assert.Equal(["skip", "x"], Assert.IsType<string[]>(proof.SliceInputNames));
        Assert.Throws<NotSupportedException>(() =>
            MicroBatches.Inspect(source, feeds, true, requireSampleAxis: true));
        var plan = Plan(fixture, batches: 3, requested: 2);
        var model = fixture.Model.ToByteArray();
        var values = Enumerable.Range(0, 3).SelectMany(index =>
        {
            var args = InferenceTensors.Slice(fixture.Inputs, index, 3, plan[0].SliceInputNames);
            Assert.Same(fixture.Inputs[1], args[1]);
            return Inference.Compare(model, plan, args.ToArray())["y"].AsTensor<float>().ToArray();
        });
        Assert.Equal(Inference.Run(model, fixture.Inputs)["y"].AsTensor<float>().ToArray(), values);
    }

    [Theory]
    [InlineData("non-leading-input")]
    [InlineData("non-leading-output")]
    [InlineData("static-output")]
    [InlineData("mismatched-output")]
    [InlineData("softmax")]
    [InlineData("aggregate")]
    [InlineData("mask")]
    public void AnInferredAxisIsOnlyACandidateUntilEveryOperatorIsProven(string reason)
    {
        var fixture = ArbitraryRows();
        var graph = fixture.Model.Graph;
        switch (reason)
        {
            case "non-leading-input":
                graph.Input.Single(v => v.Name == "context").Type.TensorType.Shape.Dim[1].DimParam = "observations";
                break;
            case "non-leading-output":
                graph.Output[0].Type.TensorType.Shape.Dim[1].DimParam = "observations";
                break;
            case "static-output":
                graph.Output[0].Type.TensorType.Shape.Dim[0].DimValue = 4;
                break;
            case "mismatched-output":
                graph.Output.Add(Tensor("offset", 1, "other", 4));
                break;
            case "mask":
                graph.Input.Add(Tensor("mask", 9, 4, 1));
                fixture = fixture with { Inputs = [.. fixture.Inputs, Input("mask", new bool[4], 4, 1)] };
                graph.Node.Insert(0, Op("Where", ["mask", "x", "skip"], "hidden"));
                graph.Node[1].Input[0] = "hidden";
                break;
            default:
                bool normalize = reason == "softmax";
                var operation = Op(normalize ? "Softmax" : "ReduceMean", ["x"], "reduced");
                operation.Attribute.Add(normalize
                    ? new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = 0 }
                    : new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 0 } });
                graph.Node.Insert(0, operation);
                graph.Node.Insert(1, Op("Add", ["x", "reduced"], "mixed"));
                graph.Node[2].Input[0] = "mixed";
                break;
        }
        Assert.Throws<NotSupportedException>(() => Plan(fixture, batches: 3));
        Assert.Equal(1, Assert.Single(Plan(fixture)).MicroBatchCount);
    }
}
