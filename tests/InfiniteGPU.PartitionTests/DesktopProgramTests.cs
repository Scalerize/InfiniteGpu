using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx.Graph;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class DesktopProgramTests
{
    private const int Budget = 1 << 20;
    private static ModelProto Projection(bool dynamic)
    {
        var model = Model();
        var graph = model.Graph;
        model.OpsetImport[0].Version = 26;
        graph.Input.Add(Tensor("data", 1, dynamic ? "rows" : 2, 2));
        graph.Output.Add(Tensor("scores", 1, dynamic ? "rows" : 2, 2));
        graph.Initializer.Add(new TensorProto { Name = "weights", DataType = 1, Dims = { 2, 2 },
            RawData = ByteString.CopyFrom(System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                new float[] { 1, 0, -1, 2 }.AsSpan())) });
        graph.Node.Add(Op("MatMul", ["data", "weights"], "scores"));
        return model;
    }

    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    [InlineData(false, 13)]
    [InlineData(true, 13)]
    public void SameOperatorRevisionIsEligibleBeforeAndAfterSpecialization(bool dynamic, int ir)
    {
        var model = Projection(dynamic);
        model.IrVersion = ir;
        var source = model.ToByteArray();
        using var stream = new MemoryStream(source);
        var signature = new OnnxSignatureReader(stream, default).Read();
        Assert.True(signature.KernelProfile?.CpuOnly);
        var preview = GraphArithmetic.Inspect(stream, signature, default).KernelProfile;
        var direct = Parser.GetInputOutputNames(model).KernelProfile;
        Assert.Equal(preview, direct);
        Assert.True(preview?.CpuOnly != true);
        if (dynamic) Assert.Null(preview?.Work);
        else Assert.Equal(16L, preview?.Work?.Operations);
        Assert.True(KernelPlacement.Inspect(source, true, default)?.CpuOnly == false);
        var projected = DesktopProgram.Prepare(model, default);
        Assert.Equal(KernelRuntimeDto.DesktopOpset, projected.OpsetImport.Single().Version);
        Assert.Same(model.Graph, projected.Graph);
        Assert.Equal(source, model.ToByteArray());

        var admitted = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true, prepareNpu: true);
        Assert.False(admitted.RequiresExtendedCpu);
        NamedOnnxValue[] data = [Input("data", new[] { 1f, 4f, -2f, 3f }, 2, 2)];
        Assert.InRange(admitted.Verify(data, default), 1, Budget);
        Assert.True(admitted.DirectMlEligible);
        Assert.Equal(16, admitted.Operations);
        Assert.Equal(projected.ToByteArray(), admitted.Executable);
        Assert.Equal(new float[] { -3, 8, -5, 6 }, Inference.Run(admitted.Executable, data)["scores"].AsTensor<float>());
        if (dynamic)
        {
            data = [Input("data", new[] { 9f, 1f }, 1, 2)];
            admitted.Verify(data, default);
            Assert.Equal(8, admitted.Operations);
            Assert.Equal(new float[] { 8, 2 }, Inference.Run(admitted.Executable, data)["scores"].AsTensor<float>());
        }
    }

    [Fact]
    public void ANewOperatorMustCompileToAnEquivalentCheckedProgram()
    {
        var model = Projection(false);
        var graph = model.Graph;
        graph.Initializer.Add(new TensorProto { Name = "axis", DataType = 7, Int64Data = { 1 } });
        graph.Node[0].Output[0] = "partial";
        graph.Node.Add(Op("CumProd", ["partial", "axis"], "scores"));
        var source = model.ToByteArray();
        var admitted = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true, prepareNpu: true);
        Assert.False(admitted.RequiresExtendedCpu);
        var equivalent = ModelProto.Parser.ParseFrom(admitted.Executable);
        Assert.DoesNotContain(equivalent.Graph.Node, n => n.OpType == "CumProd");
        Assert.True(equivalent.OpsetImport.Single().Version <= KernelRuntimeDto.DesktopOpset);
        NamedOnnxValue[] data = [Input("data", new[] { 1f, 4f, -2f, 3f }, 2, 2)];
        Assert.InRange(admitted.Verify(data, default), 1, Budget);
        Assert.Equal(new float[] { -3, -24, -5, -30 }, Inference.Run(admitted.Executable, data)["scores"].AsTensor<float>());
        Assert.Equal(source, model.ToByteArray());
        var limited = new ExecutionAdmission(source, 2 * source.Length, Budget, default, prepareDirectMl: true);
        Assert.True(limited.RequiresExtendedCpu);
        Assert.Equal(source, limited.Executable);
        graph.Initializer.RemoveAt(1);
        graph.Input.Add(Tensor("axis", 7));
        Assert.Same(model, DesktopProgram.Prepare(model, default));
    }

    [Theory]
    [InlineData("future")]
    [InlineData("abi")]
    [InlineData("nested")]
    [InlineData("unknown")]
    [InlineData("initializer")]
    [InlineData("attributes")]
    [InlineData("domain")]
    [InlineData("quantized")]
    public void NoHeaderOnlyConversionAcrossIncompatibleSchemas(string kind)
    {
        var model = Projection(false);
        var graph = model.Graph;
        switch (kind)
        {
            case "future": model.OpsetImport[0].Version = 27; break;
            case "abi": model.IrVersion = 14; break;
            case "nested": graph.Node.Add(new NodeProto { OpType = "If", Attribute =
                { new AttributeProto { Type = AttributeProto.Types.AttributeType.Graph, G = new GraphProto() } } }); break;
            case "unknown": graph.Node.Add(Op("Custom", ["scores"], "other")); break;
            case "initializer": graph.Initializer[0].DataType = 16; break;
            case "attributes": graph.Node[0].Attribute.Add(new AttributeProto { Name = "transB" }); break;
            case "domain": graph.Node.Add(new NodeProto { OpType = "Add", Domain = "private" }); break;
            case "quantized": graph.Node.Add(Op("BitCast", ["scores"], "raw")); break;
            default: throw new InvalidOperationException();
        }
        Assert.Same(model, DesktopProgram.Prepare(model, default));
        Assert.Throws<OperationCanceledException>(() => DesktopProgram.Prepare(model, new CancellationToken(true)));
    }
}
