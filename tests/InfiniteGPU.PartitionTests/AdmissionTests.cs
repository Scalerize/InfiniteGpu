using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class AdmissionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CapacityInvertsEveryProcessBucketAndNeverLosesAByteAtTheBoundary(bool accelerator)
    {
        const long bucket = 64L << 20;
        for (long edge = 0; edge <= 128L << 30; edge += bucket)
        foreach (long bytes in new[] { edge, edge + 1, edge + bucket - 1 })
        {
            long graph = OnnxMemory.GraphCapacity(bytes, accelerator);
            if (graph > 0) Assert.True(OnnxMemory.Committed(graph, accelerator) <= bytes);
            Assert.True(OnnxMemory.Committed(graph + 1, accelerator) > bytes);
        }
    }

    [Fact]
    public void BudgetCoversModelFeedsLiveResultAndManagedCopy()
    {
        byte[] model = Chain(1).ToByteArray();
        NamedOnnxValue[] feeds = [Input("x0", new float[64 * 64], 64, 64)];
        int minimum = model.Length + 3 * 64 * 64 * sizeof(float);
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(model, feeds, minimum - 1));
        var exact = Assert.Single(Compiler.Compile(model, feeds, minimum));
        Assert.Same(model, exact.ModelBytes);
        Assert.Equal(minimum, exact.EstimatedMemoryBytes);
        Assert.Single(Compiler.Compile(model, feeds, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Compiler.Compile(model, feeds, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Compiler.Compile(model, feeds, minimum, 257));
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(model, feeds, minimum, 2));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            Compiler.Compile(model, feeds, minimum, 0, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void AutomaticPlanningSplitsOnCapacityAndHonoursExplicitStageCount()
    {
        var model = Weighted().ToByteArray();
        NamedOnnxValue[] feeds = [Input("input", Enumerable.Range(0, 32).Select(i => (float)i).ToArray(), 1, 32)];
        const int budget = 9700;
        var automatic = Compiler.Compile(model, feeds, budget);
        Assert.Equal(2, automatic.Count);
        Assert.All(automatic, stage => Assert.InRange(stage.EstimatedMemoryBytes, 8192, budget));
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(model, feeds, budget, 1));
        var divided = Compiler.Compile(model, feeds, 8192);
        Assert.True(divided.Count > automatic.Count);
        Assert.All(divided, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, 8192));
        Inference.Compare(model, divided, feeds);
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(model, feeds, 256));
        Assert.Single(Compiler.Compile(model, feeds, budget * 2));
        Assert.Equal(2, Compiler.Compile(model, feeds, budget * 2, 2).Count);
        Inference.Compare(model, automatic, feeds);
    }

    [Fact]
    public void AutomaticPlacementUsesActualCapacitiesAndKeepsMemoryAndDiskPaired()
    {
        var model = Weighted().ToByteArray();
        NamedOnnxValue[] data = [Input("input", new float[32], 1, 32)];
        const int small = 9700;
        long disk = StageCapacityDto.RequiredDisk(model.Length);
        StageCapacityDto large = new(2 * small, disk);
        StageCapacityDto constrained = new(small, disk);
        StageCapacityDto noSpace = new(2 * small, disk - 1);
        StageCapacityDto noMemory = new(256, disk);

        CompiledOnnxStage[] Split(long ceiling, params StageCapacityDto[] pcs) =>
            Compiler.CompileStages(model, data, ceiling, capacities: pcs).ToArray();

        Assert.Single(Split(0, large, constrained));
        Assert.Equal(2, Split(small, large, constrained).Length);
        Assert.Equal(2, Split(0, constrained, noMemory).Length);
        var plan = Split(0, noSpace, constrained);
        Assert.Equal(2, plan.Length);
        Assert.All(plan, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, small));
        Inference.Compare(model, plan, data);
        Assert.Throws<InvalidOperationException>(() => Split(0, noMemory, noSpace));
        Assert.Throws<InvalidOperationException>(() => Split(256, large));
    }

    [Fact]
    public void LargestUnevenBatchControlsPeakAndProducesEverySampleExactlyOnce()
    {
        var graph = Chain(3);
        var source = graph.ToByteArray();
        var data = Enumerable.Range(-160, 320).Select(i => (float)i).ToArray();
        NamedOnnxValue[] inputs = [Input("x0", data, 5, 64)];
        int limit = source.Length + 3 * 3 * 64 * sizeof(float);
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(source, inputs, limit, 1));
        var plan = Compiler.Compile(source, inputs, limit, 1, microBatchCount: 2);
        Assert.Equal(limit, Assert.Single(plan).EstimatedMemoryBytes);
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(source, inputs, limit - 1, 1, microBatchCount: 2));
        var suggestion = Partitioner.PartitionInput(graph, inputs.ToList(), limit);
        Assert.NotNull(suggestion);
        Assert.Equal(2, suggestion.PartitionCount);

        var expected = Inference.Run(source, inputs)["x3"].AsTensor<float>().ToArray();
        var pieces = new List<float>();
        for (int i = 0; i < 2; i++)
        {
            var feeds = InferenceTensors.Slice(inputs, i, 2).ToArray();
            pieces.AddRange(Inference.Compare(source, plan, feeds)["x3"].AsTensor<float>());
        }
        Assert.Equal(expected, pieces);
    }

    [Fact]
    public void RejectsMixingSamplesSemanticSequenceAxesAndUnsupportedShapes()
    {
        var graph = Chain(1);
        NamedOnnxValue[] inputs = [Input("x0", new float[320], 5, 64)];
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph.ToByteArray(), inputs, 8192, 1, microBatchCount: 6));
        graph.Graph.Node[0].OpType = "Softmax";
        graph.Graph.Node[0].Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = 0 });
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph.ToByteArray(), inputs, 8192, 1, microBatchCount: 2));
        graph = Chain(1);
        graph.Graph.Input[0].Type.TensorType.Shape.Dim[0].DimParam = "sequence";
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph.ToByteArray(), inputs, 8192, 1, microBatchCount: 2));
        graph = Chain(1);
        graph.Graph.Output[0].Type.TensorType.Shape.Dim[1].DimValue = 2;
        Assert.Throws<ArgumentException>(() => Compiler.Compile(graph.ToByteArray(), inputs, 8192));
        graph.Graph.Node[0].Input[0] = "unknown";
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(graph.ToByteArray(), inputs, 8192));
        graph = Chain(1);
        graph.Graph.Node[0].Output[0] = "x0";
        Assert.Throws<InvalidOperationException>(() => Compiler.Compile(graph.ToByteArray(), inputs, 8192));
        graph = Chain(1);
        graph.Graph.Node[0].OpType = "DataDependentOperator";
        graph.Graph.Output[0].Type.TensorType.Shape = null;
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(graph.ToByteArray(), inputs, 8192));
    }

    [Fact]
    public void ExplicitIntegerShapeFeedControlsAnUnannotatedReshape()
    {
        var model = Model("reshape");
        var graph = model.Graph;
        graph.Input.Add(Tensor("data", 1, "batch", 6));
        graph.Input.Add(Tensor("new_shape", 7, 2));
        graph.Node.Add(Op("Reshape", ["data", "new_shape"], "view"));
        graph.Node.Add(Op("Neg", ["view"], "y"));
        graph.Output.Add(Tensor("y", 1, "rows", "columns"));
        NamedOnnxValue[] feeds = [Input("data", new float[12], 2, 6), Input("new_shape", new long[] { 4, 3 }, 2)];
        var stages = Compiler.Compile(model.ToByteArray(), feeds, 4096, 2);
        Assert.Equal(48, stages[1].TransferBytes);
        var result = Inference.Compare(model.ToByteArray(), stages, feeds);
        Assert.Equal([4, 3], result["y"].AsTensor<float>().Dimensions.ToArray());
    }

    [Fact]
    public void OutputFromInputKeepsScalarShapeWithoutCreatingUnneededStages()
    {
        var model = Model("passthrough");
        model.Graph.Input.Add(Tensor("x", 7));
        model.Graph.Output.Add(Tensor("x", 7));
        NamedOnnxValue[] feeds = [Input("x", new long[] { 123456789012345 })];
        var bytes = model.ToByteArray();
        var stages = Compiler.Compile(bytes, feeds, 1024, 1);
        var stage = Assert.Single(stages);
        Assert.True(stage.IsTerminal);
        Assert.Equal(["x"], stage.FinalOutputNames);
        Assert.Empty(Inference.Compare(bytes, stages, feeds)["x"].AsTensor<long>().Dimensions.ToArray());
    }

    [Theory]
    [InlineData(256, 256)]
    [InlineData(4096, 12)]
    public void LargeGraphsKeepACompleteOrderedPlan(int nodes, int requested)
    {
        var source = Chain(nodes).ToByteArray();
        NamedOnnxValue[] inputs = [Input("x0", new float[128], 2, 64)];
        var stages = Compiler.Compile(source, inputs, 1 << 20, requested);
        Assert.Equal(requested, stages.Count);
        Assert.Equal(nodes, stages.Sum(stage => Parser.Deserialize(stage.ModelBytes).Graph.Node.Count));
        Assert.Equal(nodes == requested ? "x255" : stages[^2].OutputNames[0], stages[^1].InputNames[0]);
        Assert.Single(stages, stage => stage.IsTerminal);
        Assert.True(stages[^1].IsTerminal);
    }

    internal static ModelProto Weighted()
    {
        var model = Model("two_weights");
        var graph = model.Graph;
        graph.Input.Add(Tensor("input", 1, "batch", 32));
        string previous = "input";
        for (int i = 0; i < 2; i++)
        {
            var data = new float[32 * 32];
            for (int n = 0; n < 32; n++) data[n * 32 + n] = i + 2;
            var bytes = new byte[4096];
            Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
            var weight = new TensorProto
            {
                Name = $"w{i}", DataType = 1, Dims = { 32, 32 }, RawData = ByteString.CopyFrom(bytes)
            };
            graph.Initializer.Add(weight);
            graph.Node.Add(Op("MatMul", [previous, weight.Name], $"y{i}"));
            previous = $"y{i}";
        }
        graph.Output.Add(Tensor(previous, 1, "batch", 32));
        return model;
    }
}
