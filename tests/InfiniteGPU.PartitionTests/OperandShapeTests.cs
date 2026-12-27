using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class OperatorShapeTests
{
    [Theory]
    [InlineData(-7, 4, 1)]
    [InlineData(7, -4, -1)]
    [InlineData(-7, -4, -3)]
    [InlineData(7, 4, 3)]
    public void ShapeModuloUsesTheDivisorSign(long x, long y, long expected)
    {
        var op = Op("Mod", ["x", "y"], "z");
        TensorLayout?[] inputs = [new(7, [1], [x]), new(7, [], [y])];
        var computed = ShapeInference.Output(op, inputs, 0, null);
        Assert.Equal(expected, Assert.Single(computed.Integers!));
        var m = Model();
        m.Graph.Input.Add(Tensor("x", 7, 1));
        m.Graph.Input.Add(Tensor("y", 7));
        m.Graph.Node.Add(op);
        m.Graph.Output.Add(Tensor("z", 7, 1));
        var values = Inference.Run(m.ToByteArray(), [Input("x", new[] { x }, 1), Input("y", new[] { y })]);
        Assert.Equal(computed.Integers, values["z"].AsTensor<long>().ToArray());
        op.Attribute.Add(Number("fmod", 1));
        Assert.Null(ShapeInference.Output(op, inputs, 0, null).Integers);
    }

    [Fact]
    public void BooleanShapesPreserveBroadcastAndRejectTruncation()
    {
        var unequal = Op("Not", ["condition"], "unmatched");
        var predicate = ShapeInference.Output(unequal, [new(9, [3], [0, 1, 0])], 0, null);
        var both = ShapeInference.Output(Op("And", ["x", "y"], "z"), [predicate, new(9, [], [1])], 0, null);
        Assert.Equal([1L, 0L, 1L], both.Integers!);
        Assert.Null(ShapeInference.Output(Op("Neg", ["x"], "y"), [new(6, [], [int.MinValue])], 0, null).Integers);
        var division = Op("Div", ["x", "y"], "z");
        Assert.Null(ShapeInference.Output(division, [new(7, [], [3]), new(7, [], [0])], 0, null).Integers);
        Assert.Null(ShapeInference.Output(division, [new(6, [], [int.MinValue]), new(6, [], [-1])], 0, null).Integers);
    }

    [Theory]
    [InlineData("not_larger", 3, 5)]
    [InlineData("not_smaller", 4, 8)]
    public void ResizePreservingAspectUsesHalfUpRounding(string policy, int height, int width)
    {
        var resize = Op("Resize", ["x", "", "", "size"], "hidden");
        resize.Attribute.Add(Vector("axes", 2, 3));
        resize.Attribute.Add(Text("keep_aspect_ratio_policy", policy));
        Compare(resize, [Data("x", 1, 2, 2, 4), Input("size", new long[] { 4, 5 }, 2)], [1, 2, height, width], 19);
    }

    [Fact]
    public void LegacyWeightsRemainNonOverridableAcrossStageCuts()
    {
        var model = Model();
        model.IrVersion = 3;
        model.OpsetImport[0].Version = 7;
        var graph = model.Graph;
        graph.Input.Add(Tensor("bias", 1, 2));
        graph.Input.Add(Tensor("x", 1, 2));
        graph.Initializer.Add(new TensorProto { Name = "bias", DataType = 1, Dims = { 2 }, FloatData = { 1, 2 } });
        graph.Node.Add(Op("Add", ["x", "bias"], "sum"));
        graph.Node.Add(Op("Relu", ["sum"], "out"));
        graph.Output.Add(Tensor("out", 1, 2));
        NamedOnnxValue[] data = [Input("x", new float[] { 1, -3 }, 2)];
        byte[] source = model.ToByteArray();
        var stages = Compiler.Compile(source, data, 1 << 20, 2);
        Assert.Equal(2, stages.Count);
        var result = Inference.Compare(source, stages, data);
        Assert.Equal([2f, 0f], result["out"].AsTensor<float>().ToArray());
        foreach (var stage in stages)
        {
            var part = ModelProto.Parser.ParseFrom(stage.ModelBytes);
            Assert.Equal(4, part.IrVersion);
            Assert.Equal(7, Assert.Single(part.OpsetImport).Version);
            Assert.DoesNotContain("bias", stage.InputNames);
        }
        var admission = new ExecutionAdmission(source, 1 << 20, 1024, default);
        Assert.Throws<InvalidDataException>(() => admission.Verify([data[0], Data("bias", 2)], default));
        graph.Input[0] = Tensor("bias", 1, 4);
        Assert.Throws<ArgumentException>(() => new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1024, default));
        graph.Input.RemoveAt(0);
        Assert.Throws<InvalidDataException>(() => new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1024, default));
    }

    [Fact]
    public void ADeclaredSelectionIsAnOutputConstraintAndCannotReduceAdmission()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 4));
        graph.Node.Add(Op("NonZero", ["x"], "coords"));
        graph.Output.Add(Tensor("coords", 7, 1, 1));
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, 1 << 20, 1024, default);
        var insufficient = new ExecutionAdmission(source, 1 << 20, 16, default);
        NamedOnnxValue[] feeds = [Input("x", new float[] { 0, 0, 1, 0 }, 4)];
        Assert.Throws<InsufficientMemoryException>(() => insufficient.Verify(feeds, default));
        admission.Verify(feeds, default);
        var outputs = Inference.Run(source, feeds);
        admission.VerifyOutputs([InferenceTensors.Copy(outputs["coords"], 1024)]);
        feeds[0] = Input("x", new float[] { 0, 0, 1, 1 }, 4);
        admission.Verify(feeds, default);
        outputs = Inference.Run(source, feeds);
        Assert.Throws<InvalidDataException>(() => admission.VerifyOutputs([InferenceTensors.Copy(outputs["coords"], 1024)]));
        Assert.Throws<InvalidDataException>(() => admission.VerifyOutputs([]));
        graph.Output[0] = Tensor("coords", 7, 1, 5);
        var impossible = new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1024, default);
        Assert.Throws<ArgumentException>(() => impossible.Verify(feeds, default));
        graph.Output[0] = Tensor("coords", 7, 1, 1);
        graph.Node.Add(Op("Identity", ["coords"], "copy"));
        graph.Output.Add(Tensor("copy", 7, 1, "length"));
        var reused = new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1024, default);
        Assert.Throws<ArgumentException>(() => reused.Verify(feeds, default));
    }
}
