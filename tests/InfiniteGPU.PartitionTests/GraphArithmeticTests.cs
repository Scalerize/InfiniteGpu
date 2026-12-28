using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class GraphArithmeticTests
{
    private static ModelProto Dense(object rows)
    {
        var model = Model("private_projection");
        var graph = model.Graph;
        graph.Input.Add(Tensor("signal", 1, rows, 8));
        graph.ValueInfo.Add(Tensor("hidden", 1, rows, 12));
        graph.Output.Add(Tensor("answer", 1, rows, 8));
        var values = Enumerable.Range(0, 96).Select(i => (i % 7 - 3) / 8f).ToArray();
        var data = ByteString.CopyFrom(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
        graph.Initializer.Add(new TensorProto { Name = "left", DataType = 1, Dims = { 8, 12 }, RawData = data });
        graph.Initializer.Add(new TensorProto { Name = "right", DataType = 1, Dims = { 12, 8 }, RawData = data });
        graph.Node.Add(Op("MatMul", ["signal", "left"], "hidden"));
        graph.Node.Add(Op("Gemm", ["hidden", "right"], "answer"));
        return model;
    }

    [Fact]
    public void SenderStageAndLocalWorkerShareArithmeticWithoutForwardingShapesOrNames()
    {
        var model = Dense(4);
        var bytes = model.ToByteArray();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            var expected = new GraphWorkloadDto(1536, 1216, 2, new(768, 768, 0, 0, 0))
                { FeedBytes = 128, WeightBytes = 768, OutputBytes = 128 };
            var signature = Parser.GetInputOutputNames(path, selfContained: true);
            Assert.Equal(expected, signature.KernelProfile?.Work);
            Assert.Equal(expected, Parser.GetInputOutputNames(model).KernelProfile?.Work);
            var wire = JsonSerializer.Serialize(signature.KernelProfile, JsonSerializerOptions.Web);
            foreach (string value in new[] { "private_projection", "hidden", "signal", "left", "answer", "shape" })
                Assert.DoesNotContain(value, wire);
            var profile = JsonSerializer.Deserialize<KernelProfileDto>(wire, JsonSerializerOptions.Web);
            Assert.True(profile!.IsValid() && KernelRuntimeDto.Current.Supports(profile));
            Assert.Equal(expected, profile.Work);
            Assert.Null(Parser.GetInputOutputNames(path, listParameters: true).KernelProfile?.Work);
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(bytes, model.ToByteArray());

            NamedOnnxValue[] feeds = [Input("signal", Enumerable.Range(0, 32).Select(i => i / 32f).ToArray(), 4, 8)];
            var admitted = new ExecutionAdmission(bytes, 1 << 24, 1 << 20, default);
            admitted.Verify(feeds, default);
            Assert.Equal(expected.Arithmetic, admitted.Arithmetic);
            Assert.Equal((double)expected.TensorBytes, admitted.TensorBytes);
            var parts = Compiler.Compile(bytes, feeds, 1 << 24, 2);
            Assert.Equal(2, parts.Count);
            Assert.Equal(new GraphWorkloadDto(768, 704, 1, new(768, 0, 0, 0, 0))
                { WeightBytes = 384, FeedBytes = 128, OutputBytes = 192 }, parts[0].Work);
            Assert.Equal(new GraphWorkloadDto(768, 704, 1, new(0, 768, 0, 0, 0))
                { WeightBytes = 384, FeedBytes = 192, OutputBytes = 128 }, parts[1].Work);
            Inference.Compare(bytes, parts, feeds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ForwardedInputCrossesBothDirectionsAndIsStoredOnlyOnce()
    {
        var model = Dense(4);
        model.Graph.Output.Add(Tensor("signal", 1, 4, 8));
        Assert.Equal(new GraphWorkloadDto(1536, 1216, 2, new(768, 768, 0, 0, 0))
            { WeightBytes = 768, FeedBytes = 128, OutputBytes = 256 }, Parser.GetInputOutputNames(model).KernelProfile?.Work);
        NamedOnnxValue[] feeds = [Input("signal", new float[32], 4, 8)];
        var parts = Compiler.Compile(model.ToByteArray(), feeds, 1 << 24, 2);
        Assert.Equal(new GraphWorkloadDto(768, 832, 1, new(0, 768, 0, 0, 0))
            { WeightBytes = 384, FeedBytes = 320, OutputBytes = 256 }, parts[1].Work);
    }

    [Fact]
    public void UnknownFeedsDeferTheEstimateAndAliasedOperandsCountStorageOnce()
    {
        var dynamicGraph = Dense("rows");
        Assert.Null(Parser.GetInputOutputNames(dynamicGraph).KernelProfile?.Work);
        var model = Model();
        model.Graph.Input.Add(Tensor("x", 1, 4, 4));
        model.Graph.Output.Add(Tensor("y", 1, 4, 4));
        model.Graph.Node.Add(Op("MatMul", ["x", "x"], "y"));
        var profile = Assert.IsType<KernelProfileDto>(Parser.GetInputOutputNames(model).KernelProfile);
        Assert.Equal(new GraphWorkloadDto(128, 128, 1, new(128, 0, 0, 0, 0))
            { FeedBytes = 64, OutputBytes = 64 }, profile.Work);
        var extended = profile with { CpuOnly = true, Work = null, Operators = profile.Operators | KernelProfileDto.SpecializedShapes };
        Assert.Null(GraphArithmetic.Inspect(model, extended, default)?.Work);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => GraphArithmetic.Inspect(model, profile, cancelled.Token));
    }
}
