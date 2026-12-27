using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class DenseKernelTests
{
    internal static ModelProto Unary(string operation, int type, int version)
    {
        var model = Model();
        var graph = model.Graph;
        model.OpsetImport[0].Version = version;
        graph.Input.Add(Tensor("data", type, 4));
        var node = Op(operation, ["data"], "result");
        if (operation == "Pad")
        {
            node.Input.Add("pads");
            graph.Initializer.Add(new TensorProto { Name = "pads", DataType = 7, Dims = { 2 }, Int64Data = { 1, 2 } });
        }
        graph.Node.Add(node);
        graph.Output.Add(Tensor("result", type, operation == "Pad" ? 7 : 4));
        return model;
    }

    private static void Check(ModelProto model, bool cpu, bool admission = true)
    {
        var bytes = model.ToByteArray();
        using var stream = new MemoryStream(bytes, writable: false);
        var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
        Assert.Equal(profile, Parser.GetInputOutputNames(model).KernelProfile);
        Assert.Equal(cpu, profile?.CpuOnly == true);
        if (cpu)
        {
            Assert.True(KernelRuntimeDto.Current.Supports(profile!));
            Assert.False(profile!.AllowsPlacement(true, false));
            Assert.Throws<NotSupportedException>(() => KernelPlacement.Inspect(bytes, true, default));
        }
        if (admission)
            Assert.Equal(cpu, new ExecutionAdmission(bytes, 1 << 20, 1 << 20, default).RequiresExtendedCpu);
        Assert.Equal(bytes, model.ToByteArray());
    }

    [Theory]
    [InlineData("Cos", 11, 7)]
    [InlineData("Cos", 11, 17)]
    [InlineData("Cos", 11, 22)]
    [InlineData("Cos", 11, 25)]
    [InlineData("Pad", 16, 21)]
    [InlineData("Pad", 16, 23)]
    [InlineData("Pad", 16, 24)]
    [InlineData("Pad", 16, 25)]
    public void OnlyTheRequiredDataTypeSelectsAnAdditionalCpuKernel(string name, int type, int version)
    {
        var schema = LibrarySchemas.Standard.Onnx(new("", name, version))!;
        var key = new OperatorKey("", name, schema.Since!.Value);
        Assert.Equal(KernelProviders.None, RuntimeKernels.Desktop.Providers(key, "T", (ScalarType)type));
        Assert.Equal(KernelProviders.Cpu, RuntimeKernels.CpuExtension.Providers(key, "T", (ScalarType)type));
        Check(Unary(name, type, version), true);
        var ordinary = Unary(name, 1, version);
        ordinary.Graph.Input.Add(Tensor("unrelated", type, 4));
        Check(ordinary, false);
        var qualified = Unary(name, type, version);
        qualified.Graph.Node[0].Domain = qualified.OpsetImport[0].Domain = "ai.onnx";
        Check(qualified, true);
        qualified.Graph.Node[0].Domain = qualified.OpsetImport[0].Domain = "vendor";
        Check(qualified, false, admission: false);
    }

    [Theory]
    [InlineData("Cos", 11, 22)]
    [InlineData("Pad", 16, 21)]
    public void TypedIntermediatesAndOverridableWeightsAreNotPublicPortGuesses(string name, int type, int version)
    {
        var model = Unary(name, type, version);
        var graph = model.Graph;
        graph.Input[0] = Tensor("source", 1, 4);
        graph.Output[0] = Tensor("scores", 1, name == "Pad" ? 7 : 4);
        graph.Node.Insert(0, PortableKernels.Cast("", "source", "data", type));
        graph.Node.Add(PortableKernels.Cast("", "result", "scores", 1));
        Check(model, true);
        graph.Node.RemoveAt(0);
        graph.Input.Add(Tensor("data", type, 4));
        graph.Initializer.Add(new TensorProto
        {
            Name = "data", DataType = type, Dims = { 4 },
            RawData = ByteString.CopyFrom(new byte[TensorLayout.Bytes(type, 4)])
        });
        Check(model, true);
        Assert.Equal("source", Assert.Single(Parser.GetInputOutputNames(model).Inputs).Name);
        graph.Input.RemoveAt(1);
        Check(model, true);
        var constant = Op("Constant", [], "data");
        constant.Attribute.Add(new AttributeProto
        {
            Name = "value", Type = AttributeProto.Types.AttributeType.Tensor, T = graph.Initializer[^1]
        });
        graph.Initializer.RemoveAt(graph.Initializer.Count - 1);
        graph.Node.Insert(0, constant);
        Check(model, true);
    }

    [Fact]
    public void TheBoundaryItselfIsATypedWitnessForEachCompiledStage()
    {
        var model = Unary("Cos", 11, 22);
        model.Graph.Node[0].Output[0] = "intermediate";
        model.Graph.Node.Add(Op("Identity", ["intermediate"], "result"));
        Check(model, true);
        var inputs = new[] { Input("data", new[] { .1, .2, .3, .4 }, 4) };
        var stages = Compiler.Compile(model.ToByteArray(), inputs, 1 << 20, 2);
        Assert.Equal(2, stages.Count);
        Check(ModelProto.Parser.ParseFrom(stages[0].ModelBytes), true);
        Check(ModelProto.Parser.ParseFrom(stages[1].ModelBytes), false);
    }

    [Fact]
    public void ExistingConversionsAndAcceleratorKernelsStayEligible()
    {
        Check(Unary("Cos", 11, 6), false, admission: false);
        Check(Unary("Pad", 16, 20), false, admission: false);
        Check(Unary("Cos", 16, 22), false);
        Check(Unary("LpNormalization", 11, 22), false);
        Check(Unary("Trilu", 6, 14), false);
        Check(Unary("SpaceToDepth", 2, 13), false, admission: false);
    }
}
