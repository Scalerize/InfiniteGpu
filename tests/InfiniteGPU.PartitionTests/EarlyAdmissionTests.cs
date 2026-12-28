using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.PartitionTests;

public sealed class EarlyAdmissionTests
{
    [Theory]
    [InlineData(1, "Split")]
    [InlineData(1, "Upsample")]
    [InlineData(7, "Upsample")]
    [InlineData(9, "Upsample")]
    [InlineData(1, "Tile")]
    [InlineData(6, "Tile")]
    public void SpatialSignaturesKeepTheirAxisAndOrdering(int version, string op)
    {
        var model = Model();
        model.OpsetImport[0].Version = version;
        model.Graph.Input.Add(Tensor("x", 1, 1, 1, 2, 2));
        var node = Op(op, ["x"], "y");
        model.Graph.Node.Add(node);
        float[] expected;
        if (op == "Split")
        {
            node.Output.Add("other");
            node.Attribute.Add(new AttributeProto { Name = "axis", Type = Attr.Int, I = 3 });
            node.Attribute.Add(new AttributeProto { Name = "split", Type = Attr.Ints, Ints = { 1, 1 } });
            model.Graph.Output.Add(Tensor("y", 1, 1, 1, 2, 1));
            model.Graph.Output.Add(Tensor("other", 1, 1, 1, 2, 1));
            expected = [1, 3, 2, 4];
        }
        else
        {
            model.Graph.Output.Add(Tensor("y", 1, 1, 1, 2, 4));
            if (op == "Tile")
            {
                if (version == 1)
                {
                    node.Input.Add("count");
                    node.Input.Add("axis");
                    model.Graph.Initializer.Add(new TensorProto { Name = "count", DataType = 7, Int64Data = { 2 } });
                    model.Graph.Initializer.Add(new TensorProto { Name = "axis", DataType = 7, Dims = { 1 }, Int64Data = { 3 } });
                }
                else
                {
                    node.Input.Add("repeats");
                    model.Graph.Initializer.Add(new TensorProto { Name = "repeats", DataType = 7,
                        Dims = { 4 }, Int64Data = { 1, 1, 1, 2 } });
                }
                expected = [1, 2, 1, 2, 3, 4, 3, 4];
            }
            else
            {
                if (version == 1)
                {
                    node.Attribute.Add(new AttributeProto { Name = "height_scale", Type = Attr.Float, F = 1 });
                    node.Attribute.Add(new AttributeProto { Name = "width_scale", Type = Attr.Float, F = 2 });
                }
                else if (version == 7)
                    node.Attribute.Add(new AttributeProto { Name = "scales", Type = Attr.Floats, Floats = { 1, 1, 1, 2 } });
                else
                {
                    node.Input.Add("scales");
                    model.Graph.Initializer.Add(new TensorProto { Name = "scales", DataType = 1,
                        Dims = { 4 }, FloatData = { 1, 1, 1, 2 } });
                }
                expected = [1, 1, 2, 2, 3, 3, 4, 4];
            }
        }

        byte[] source = model.ToByteArray();
        var input = new[] { Input("x", new float[] { 1, 2, 3, 4 }, 1, 1, 2, 2) };
        var admission = new ExecutionAdmission(source, 1 << 22, 1 << 20, default);
        admission.Verify(input, default);
        Assert.Equal(model.ToByteArray(), source);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        using var output = session.Run(input);
        Assert.Equal(expected, output.SelectMany(v => v.AsTensor<float>()));
    }

    [Fact]
    public void TileCannotFoldOverridableOrNonIntegerScalars()
    {
        var model = Model();
        model.OpsetImport[0].Version = 1;
        model.Graph.Input.Add(Tensor("x", 1, 2, 2));
        model.Graph.Output.Add(Tensor("result", 1, 2, 4));
        model.Graph.Node.Add(Op("Tile", ["x", "count", "axis"], "result"));
        var scalar = new TensorProto { Name = "count", DataType = 1, FloatData = { 2.5f } };
        model.Graph.Initializer.Add(scalar);
        model.Graph.Initializer.Add(new TensorProto { Name = "axis", DataType = 1, FloatData = { 1 } });
        Assert.Throws<NotSupportedException>(() => PortableKernels.Lower(model, default));
        scalar.FloatData[0] = 2;
        Assert.Equal(7, PortableKernels.Lower(model, default).OpsetImport.Single().Version);
        model.Graph.Input.Add(Tensor("count", 1));
        Assert.Throws<NotSupportedException>(() => PortableKernels.Lower(model, default));
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 4)]
    [InlineData(3, 5)]
    [InlineData(4, 6)]
    [InlineData(5, 7)]
    [InlineData(6, 8)]
    public void TheFullGraphMovesTogetherAndKeepsTheOriginalImmutable(int version, int ir)
    {
        var model = Model();
        model.IrVersion = ir;
        model.OpsetImport[0].Version = version;
        model.Graph.Input.Add(Tensor("x", 1, 2, 2));
        model.Graph.Input.Add(Tensor("y", 1, 2, 2));
        model.Graph.Node.Add(Op("Add", ["x", "y"], "sum"));
        model.Graph.Node.Add(Op("Relu", ["sum"], "result"));
        model.Graph.Output.Add(Tensor("result", 1, 2, 2));
        byte[] source = model.ToByteArray();
        var input = new[]
        {
            Input("x", new[] { -3f, 4, 0, 1 }, 2, 2),
            Input("y", new[] { 1f, 1, 2, -2 }, 2, 2)
        };
        var admission = new ExecutionAdmission(source, 1 << 22, 1 << 20, default);
        admission.Verify(input, default);
        Assert.Equal(model.ToByteArray(), source);
        var executable = ModelProto.Parser.ParseFrom(admission.Executable);
        Assert.Equal(7, executable.OpsetImport.Single().Version);
        Assert.Same(executable, PortableKernels.Lower(executable, default));
        Assert.Equal(new[] { "Add", "Relu" }, executable.Graph.Node.Select(n => n.OpType));
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        using var output = session.Run(input);
        Assert.Equal(new float[] { 0, 5, 2, 0 }, output.Single().AsTensor<float>().ToArray());
    }

    [Fact]
    public void ReshapeGetsOneImmutableShapeWithNoNameCollision()
    {
        var model = Model();
        model.OpsetImport[0].Version = 1;
        model.Graph.Input.Add(Tensor("__ig_shape_0", 1, 2, 2));
        var step = Op("Reshape", ["__ig_shape_0"], "result");
        step.Attribute.Add(new AttributeProto { Name = "shape", Type = Attr.Ints, Ints = { 4 } });
        model.Graph.Node.Add(step);
        model.Graph.Output.Add(Tensor("result", 1, 4));
        byte[] source = model.ToByteArray();
        var input = new[] { Input("__ig_shape_0", new[] { -1f, 4, 2, .5f }, 2, 2) };
        var admission = new ExecutionAdmission(source, 1 << 22, 1 << 20, default);
        admission.Verify(input, default);
        Assert.Equal(model.ToByteArray(), source);
        var graph = ModelProto.Parser.ParseFrom(admission.Executable).Graph;
        var shape = Assert.Single(graph.Initializer);
        Assert.NotEqual(graph.Input.Single().Name, shape.Name);
        Assert.Equal(shape.Name, graph.Node.Single().Input[1]);
        Assert.Equal(4L, Assert.Single(shape.Int64Data));
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        using var output = session.Run(input);
        Assert.Equal(new float[] { -1, 4, 2, .5f }, output.Single().AsTensor<float>().ToArray());
    }

    [Fact]
    public void AnUnequalAddIsNotSilentlyTurnedIntoNumpyBroadcast()
    {
        var model = Model();
        model.OpsetImport[0].Version = 6;
        model.Graph.Input.Add(Tensor("x", 1, 2, 2));
        model.Graph.Input.Add(Tensor("y", 1, 2));
        model.Graph.Node.Add(Op("Add", ["x", "y"], "sum"));
        model.Graph.Node.Add(Op("Abs", ["sum"], "result"));
        model.Graph.Output.Add(Tensor("result", 1, 2, 2));
        Assert.Throws<NotSupportedException>(() => PortableKernels.Lower(model, default));
        Assert.Equal(6, model.OpsetImport[0].Version);
    }
}
