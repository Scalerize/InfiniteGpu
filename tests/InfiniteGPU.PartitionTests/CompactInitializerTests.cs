using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class CompactInitializerTests
{
    private const int Budget = 1 << 20;
    private static NamedOnnxValue[] Feeds() => [Input("x", new float[] { 1, 2, -1 }, 3)];

    private static ModelProto Product(bool typed = false)
    {
        var model = Model("compact");
        model.IrVersion = 10;
        model.OpsetImport[0].Version = 21;
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, 3));
        g.Input.Add(Tensor("weight", 22, 3));
        // Signed INT4 lanes [7, -2, 3]. The unused high nibble is zero.
        var weight = new TensorProto { Name = "weight", DataType = 22, Dims = { 3 } };
        if (typed) weight.Int32Data.Add(new[] { 0xe7, 3 });
        else weight.RawData = ByteString.CopyFrom(new byte[] { 0xe7, 3 });
        g.Initializer.Add(weight);
        g.Initializer.Add(new TensorProto { Name = "scale", DataType = 1, FloatData = { 0.5f } });
        g.Node.Add(Op("DequantizeLinear", ["weight", "scale"], "decoded"));
        g.Node.Add(Op("Add", ["x", "decoded"], "y"));
        g.Output.Add(Tensor("y", 1, 3));
        return model;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSameCompactWeightRunsThroughDirectAndCompiledAdmission(bool typed)
    {
        var model = Product(typed);
        byte[] source = model.ToByteArray();
        byte[] original = source.ToArray();
        var signature = Parser.GetInputOutputNames(model);
        using var stream = new MemoryStream(source);
        var streamed = new OnnxSignatureReader(stream, default).Read();
        Assert.Equal(JsonSerializer.Serialize(signature), JsonSerializer.Serialize(streamed));
        Assert.Equal("x", Assert.Single(signature.Inputs).Name);
        Assert.Equal("y", Assert.Single(signature.Outputs).Name);
        Assert.Equal(1 << 1, signature.KernelProfile!.Types);
        Assert.False(KernelProfileDto.CanTransfer(22));

        var inputs = Feeds();
        // ORT .NET also inspects overridable initializers when it opens a session.
        // An unnormalized single stage used to fail here before the first Run.
        var direct = new ExecutionAdmission(source, Budget, Budget, default);
        long peak = direct.Verify(inputs, default);
        var actual = Inference.Run(direct.Executable, inputs);
        direct.VerifyOutputs(actual.Values.Select(v => InferenceTensors.Copy(v, Budget)).ToArray());
        float[] expected = [4.5f, 1f, 0.5f];
        Assert.Equal(expected, actual["y"].AsTensor<float>().ToArray());
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(source, peak - 1, Budget, default).Verify(inputs, default));
        Assert.Throws<InvalidDataException>(() => direct.Verify([.. inputs, Input("weight", new byte[3], 3)], default));

        var stages = Compiler.Compile(source, inputs, Budget, 1);
        var stage = Assert.Single(stages);
        Assert.Equal("x", Assert.Single(stage.InputNames));
        foreach (var bytes in new[] { direct.Executable, stage.ModelBytes })
        {
            var executable = ModelProto.Parser.ParseFrom(bytes);
            Assert.Equal("x", Assert.Single(executable.Graph.Input).Name);
            Assert.Equal(model.Graph.Initializer[0], Assert.Single(executable.Graph.Initializer, i => i.Name == "weight"));
            Assert.Same(executable, PortableKernels.Lower(executable, default));
        }
        var result = Inference.Compare(direct.Executable, stages, inputs, tolerance: 0);
        Assert.Equal(expected, result["y"].AsTensor<float>().ToArray());
        var lowered = PortableKernels.Lower(model, default);
        Assert.Same(model.Graph.Initializer[0], lowered.Graph.Initializer[0]);
        Assert.Equal(original, source);
        Assert.Equal(original, model.ToByteArray());
    }

    [Theory]
    [InlineData(21, 3)]
    [InlineData(1, 3)]
    [InlineData(22, 4)]
    [InlineData(22, 1, 3)]
    public void AnInconsistentDeclarationCannotBeErased(int type, params int[] shape)
    {
        var model = Product();
        model.Graph.Input[1] = Tensor("weight", type, shape.Cast<object>().ToArray());
        var bytes = model.ToByteArray();
        Assert.Throws<InvalidDataException>(() => Compiler.Compile(bytes, Feeds(), Budget, 1));
        Assert.Throws<InvalidDataException>(() => new ExecutionAdmission(bytes, Budget, Budget, default));
    }

    [Fact]
    public void SparseWeightUsesTheLogicalShapeAndKeepsItsStorage()
    {
        var model = Product();
        var graph = model.Graph;
        graph.Initializer.RemoveAt(0);
        var sparse = new SparseTensorProto
        {
            Dims = { 3 },
            Values = new TensorProto { Name = "weight", DataType = 22, Dims = { 1 }, Int32Data = { 3 } },
            Indices = new TensorProto { DataType = 7, Dims = { 1 }, Int64Data = { 1 } }
        };
        graph.SparseInitializer.Add(sparse);
        var executable = PortableKernels.Lower(model, default);
        Assert.Equal("x", Assert.Single(executable.Graph.Input).Name);
        Assert.Same(sparse, Assert.Single(executable.Graph.SparseInitializer));
        graph.Input[1] = Tensor("weight", 22, 1);
        Assert.Throws<InvalidDataException>(() => PortableKernels.Lower(model, default));
    }

    [Fact]
    public void LegacyInputsAndPositionalSubgraphParametersAreNotRemoved()
    {
        var model = Product();
        model.IrVersion = 3;
        // LegacyInitializers owns IR 3. This lowering is only for IR 4+.
        Assert.Same(model, PortableKernels.Lower(model, default));
        model.IrVersion = 10;

        var body = new GraphProto { Name = "body" };
        body.Input.Add(Tensor("step", 7));
        body.Input.Add(Tensor("condition", 9));
        body.Input.Add(Tensor("state", 22, 3));
        body.Initializer.Add(new TensorProto { Name = "state", DataType = 22, Dims = { 3 }, Int32Data = { 1, 0 } });
        body.Node.Add(Op("Identity", ["condition"], "next_condition"));
        body.Node.Add(Op("Identity", ["state"], "next_state"));
        body.Output.Add(Tensor("next_condition", 9));
        body.Output.Add(Tensor("next_state", 22, 3));
        var loop = Op("Loop", ["", "continue", "weight"], "last");
        loop.Attribute.Add(new AttributeProto { Name = "body", Type = AttributeProto.Types.AttributeType.Graph, G = body });
        model.Graph.Input.Add(Tensor("continue", 9));
        model.Graph.Node.Add(loop);

        var executable = PortableKernels.Lower(model, default);
        Assert.Equal(new[] { "x", "continue" }, executable.Graph.Input.Select(i => i.Name));
        var nested = executable.Graph.Node[^1].Attribute[0].G;
        Assert.Equal(new[] { "step", "condition", "state" }, nested.Input.Select(i => i.Name));
    }

    [Fact]
    public void GenuinePortsAndOrdinaryDefaultsKeepTheirMeaning()
    {
        var model = Product();
        var graph = model.Graph;
        graph.Input.Add(Tensor("scale", 1));
        var lowered = PortableKernels.Lower(model, default);
        Assert.Equal(new[] { "x", "scale" }, lowered.Graph.Input.Select(i => i.Name));

        graph.Output.Add(Tensor("weight", 22, 3));
        Assert.Throws<UnsupportedOnnxPortException>(() => Parser.GetInputOutputNames(model));
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), Feeds(), Budget, 1));
        graph.Output.RemoveAt(1);
        graph.Initializer.RemoveAt(0);
        Assert.Same(model, PortableKernels.Lower(model, default));
        Assert.Throws<UnsupportedOnnxPortException>(() => Parser.GetInputOutputNames(model));
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), Feeds(), Budget, 1));
    }
}
