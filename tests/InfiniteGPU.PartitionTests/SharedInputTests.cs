using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class SharedInputTests
{
    private static readonly OnnxCompilationDto Limits = new(64 << 20, 32)
        { MaxAutoMicroBatches = 4, MaxStageRuns = 32 };
    private static readonly StageCapacityDto[] Devices = Enumerable.Repeat(
        new StageCapacityDto(64 << 20, 1L << 30), 2).ToArray();

    [Theory]
    [InlineData(4, 3, 3, false)]
    [InlineData(4, 3, 2, true)]
    [InlineData(48, 1, 0, false)]
    public void OnlyDeclaredRowsAreSlicedAcrossUnevenStages(int rows, int count, int stages, bool tensor)
    {
        var fixture = SharedInputFixture.Create(rows);
        var plan = Plan(fixture, count, stages, tensor);
        var model = fixture.Model.ToByteArray();
        int expected = count > 1 ? count : 2;
        Assert.All(plan, stage =>
        {
            Assert.Equal(expected, stage.MicroBatchCount);
            Assert.Equal(["skip", "x"], Assert.IsType<string[]>(stage.SliceInputNames));
        });
        if (stages > 0) Assert.True(plan.Length >= stages);
        var actual = new List<float>();
        for (int i = 0; i < expected; i++)
        {
            var feeds = InferenceTensors.Slice(fixture.Inputs, i, expected, plan[0].SliceInputNames).ToArray();
            Assert.Equal(fixture.Inputs.Select(v => v.Name), feeds.Select(v => v.Name));
            for (int j = 0; j < feeds.Length; j++)
            {
                if (feeds[j].Name is not ("skip" or "x")) Assert.Same(fixture.Inputs[j], feeds[j]);
                else Assert.NotSame(fixture.Inputs[j], feeds[j]);
            }
            actual.AddRange(Inference.Compare(model, plan, feeds)["y"].AsTensor<float>());
        }
        Assert.Equal(Inference.Run(model, fixture.Inputs)["y"].AsTensor<float>().ToArray(), actual);
    }

    [Theory]
    [InlineData("non-leading")]
    [InlineData("broadcast")]
    [InlineData("misnamed")]
    [InlineData("empty")]
    [InlineData("mixed-batches")]
    [InlineData("unbatched-result")]
    [InlineData("reduction")]
    public void CoincidentalDimensionsDoNotOverrideTheAxisProof(string reason)
    {
        var fixture = SharedInputFixture.Create();
        var g = fixture.Model.Graph;
        var bias = g.Input.Single(t => t.Name == "bias").Type.TensorType.Shape.Dim;
        switch (reason)
        {
            case "non-leading":
                g.Input.Single(t => t.Name == "context").Type.TensorType.Shape.Dim[1].DimParam = "batch";
                break;
            case "broadcast":
                g.Input[1] = Tensor("bias", 1, 4, 1);
                fixture.Inputs[1] = Input("bias", new float[4], 4, 1);
                break;
            case "misnamed":
                bias[0].DimParam = "batch";
                break;
            case "empty":
                bias[0].ClearValue();
                break;
            case "mixed-batches":
                g.Input.Single(t => t.Name == "skip").Type.TensorType.Shape.Dim[0].DimParam = "batch2";
                break;
            case "unbatched-result":
                g.Output.Add(Tensor("bias", 1, 4));
                break;
            case "reduction":
                var reduce = Op("ReduceMean", ["x"], "avg");
                reduce.Attribute.Add(new Onnx.AttributeProto
                    { Name = "axes", Type = Onnx.AttributeProto.Types.AttributeType.Ints, Ints = { 0 } });
                g.Node.Insert(0, reduce);
                g.Node.Insert(1, Op("Add", ["x", "avg"], "mixed"));
                g.Node[2].Input[0] = "mixed";
                break;
        }
        Assert.Throws<NotSupportedException>(() => Plan(fixture, 2));
        Assert.All(Plan(fixture), stage =>
        {
            Assert.Equal(1, stage.MicroBatchCount);
            Assert.Null(stage.SliceInputNames);
        });
    }

    [Fact]
    public void SharedIntegerShapeValuesSurviveAnUnevenSplit()
    {
        var m = Model();
        m.Graph.Input.Add(Tensor("pattern", 7, "rank"));
        m.Graph.Input.Add(Tensor("x", 1, "batch", 4));
        m.Graph.Output.Add(Tensor("y", 1, "batch", 1, 1, 4));
        m.Graph.Node.Add(Op("Reshape", ["x", "pattern"], "y"));
        var x = Input("x", Enumerable.Range(0, 16).Select(i => (float)i).ToArray(), 4, 4);
        var fixture = new SharedInputFixture(m, [Input("pattern", new long[] { 0, 1, 1, 4 }, 4), x]);
        var plan = Plan(fixture, 3);
        var names = Assert.Single(plan).SliceInputNames;
        Assert.Equal(["x"], Assert.IsType<string[]>(names));
        var values = Enumerable.Range(0, 3).SelectMany(index =>
        {
            var sliced = InferenceTensors.Slice(fixture.Inputs, index, 3, names);
            Assert.Same(fixture.Inputs[0], sliced[0]);
            return Inference.Compare(m.ToByteArray(), plan, sliced.ToArray())["y"].AsTensor<float>().ToArray();
        });
        Assert.Equal(x.AsTensor<float>().ToArray(), values);
        fixture.Inputs[0] = Input("pattern", new long[] { 4, 1, 1, 4 }, 4);
        Assert.Throws<NotSupportedException>(() => Plan(fixture, 3));
    }

    [Fact]
    public void LiveSampleColumnsUseTheContractedAxisOnUnevenBatches()
    {
        const int rows = 7, features = 7, batches = 3;
        var m = Model();
        m.Graph.Input.Add(Tensor("direction", 1, features));
        m.Graph.Input.Add(Tensor("samples", 1, "batch", features));
        m.Graph.Output.Add(Tensor("score", 1, "batch"));
        m.Graph.Node.Add(Op("Transpose", ["samples"], "columns"));
        m.Graph.Node.Add(Op("MatMul", ["direction", "columns"], "score"));
        var direction = Input("direction", Enumerable.Range(1, features).Select(i => i * .125f).ToArray(), features);
        var samples = Input("samples", Enumerable.Range(1, rows * features).Select(i => (i - 10) * .5f).ToArray(), rows, features);
        var fixture = new SharedInputFixture(m, [direction, samples]);
        var stages = Plan(fixture, batches, 2, tensor: true);
        // A column split would operate on a different number of rows on the shortest batch.
        // The fallback must reduce over features and preserve all sample boundaries.
        var nodes = stages.SelectMany(s => Onnx.ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node).ToArray();
        Assert.DoesNotContain(nodes, node => node.OpType == "Concat");
        Assert.Single(nodes, node => node.OpType == "Add");
        var selected = stages[0].SliceInputNames;
        Assert.Equal(["samples"], Assert.IsType<string[]>(selected));
        var scores = new List<float>();
        for (int batch = 0; batch < batches; batch++)
        {
            var sliced = InferenceTensors.Slice(fixture.Inputs, batch, batches, selected);
            Assert.Same(direction, sliced[0]);
            scores.AddRange(Inference.Compare(m.ToByteArray(), stages, sliced.ToArray())["score"].AsTensor<float>());
        }
        Assert.Equal(Inference.Run(m.ToByteArray(), fixture.Inputs)["score"].AsTensor<float>().ToArray(), scores);
    }

    [Fact]
    public void MissingGrantsAndMalformedStageNamesFailBeforeExecution()
    {
        var fixture = SharedInputFixture.Create();
        Assert.Throws<NotSupportedException>(() => Plan(fixture, 2, grant: false));
        Assert.Throws<NotSupportedException>(() => Plan(fixture, 5));
        Assert.Equal(1, Assert.Single(Plan(fixture, grant: false)).MicroBatchCount);
        Assert.Throws<InvalidDataException>(() => InferenceTensors.Slice(fixture.Inputs, 0, 2, ["x", "x"]));
        Assert.Throws<InvalidDataException>(() => InferenceTensors.Slice(fixture.Inputs, 0, 2, ["unknown"]));
        Assert.Throws<InvalidDataException>(() => InferenceTensors.Slice(fixture.Inputs, 0, 2, ["gain"]));
        var legacy = Compiler.CompileSource(Chain(1).ToByteArray(), [Input("x0", new float[256], 4, 64)],
            0, null, 0, default, 2, Devices, Limits, canReplicateInputs: true).ToArray();
        Assert.Null(Assert.Single(legacy).SliceInputNames);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(true, 1)]
    [InlineData(false, 5)]
    [InlineData(false, 1)]
    public void LiveProjectionOperandsPreserveRowsAndTheirFullReservation(bool batched, int columns)
    {
        const int rows = 7, k = 11, height = 3, ranks = 3, batches = 3;
        var m = Model();
        var g = m.Graph;
        int[] left = batched ? [rows, height, k] : [rows, k];
        int[] right = batched ? [rows, k, columns] : [k, columns];
        int[] residual = batched ? [rows, height, columns] : [rows, columns];
        g.Input.Add(Port("x", left, true));
        g.Input.Add(Port("w", right, batched));
        g.Input.Add(Port("skip", residual, true));
        g.Output.Add(Port("y", residual, true));
        if (batched)
        {
            g.Node.Add(Op("MatMul", ["x", "w"], "attention"));
            g.Node.Add(Op("Add", ["attention", "skip"], "y"));
        }
        else g.Node.Add(Op("Gemm", ["x", "w", "skip"], "y"));
        var summary = Op("ReduceMean", ["y"], "summary");
        summary.Attribute.Add(new Onnx.AttributeProto
            { Name = "axes", Type = Onnx.AttributeProto.Types.AttributeType.Ints, Ints = { -1 } });
        summary.Attribute.Add(new Onnx.AttributeProto { Name = "keepdims", Type = Onnx.AttributeProto.Types.AttributeType.Int, I = 0 });
        g.Node.Add(summary);
        g.Output.Add(Port("summary", residual[..^1], true));
        var fixture = new SharedInputFixture(m, [Values("x", left), Values("w", right), Values("skip", residual)]);
        var plan = Plan(fixture, batches, ranks, tensor: true);
        Assert.Equal(ranks + 1, plan.Length);
        Assert.Equal(ranks, plan[^1].PredecessorIndices.Count);
        foreach (var rank in plan.Take(ranks))
        {
            Assert.Empty(rank.PredecessorIndices);
            Assert.Contains("x", rank.InputNames);
            Assert.Contains("w", rank.InputNames);
            int width = (rows + batches - 1) / batches;
            int elements = width * k * (batched ? height : 1) + k * columns * (batched ? width : 1);
            Assert.True(rank.EstimatedMemoryBytes >= rank.MaterializedBytes + elements * sizeof(float));
        }
        var source = m.ToByteArray();
        var computed = Enumerable.Range(0, batches).Select(index =>
        {
            var sliced = InferenceTensors.Slice(fixture.Inputs, index, batches, plan[0].SliceInputNames).ToArray();
            return Inference.Compare(source, plan, sliced);
        }).ToArray();
        foreach (var (name, value) in Inference.Run(source, fixture.Inputs))
            Assert.Equal(value.AsTensor<float>().ToArray(), computed.SelectMany(part => part[name].AsTensor<float>()));

        static Onnx.ValueInfoProto Port(string name, int[] shape, bool sliced) =>
            Tensor(name, 1, [sliced ? "batch" : shape[0], .. shape.Skip(1).Cast<object>()]);
        static NamedOnnxValue Values(string name, int[] shape) => Input(name,
            Enumerable.Range(0, shape.Aggregate((a, b) => a * b)).Select(i => (i % 7 - 3) / 8f).ToArray(), shape);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GemmResidualFollowsTheOutputAxisAfterTranspose(bool columnBias)
    {
        var m = Model();
        var g = m.Graph;
        g.Input.Add(Tensor("x", 1, "batch", 4));
        g.Input.Add(Tensor("bias", 1, "batch", columnBias ? 1 : 3));
        g.Input.Add(Tensor("w", 1, 3, 4));
        g.Node.Add(Op("Transpose", ["bias"], "c"));
        var product = Op("Gemm", ["w", "x", "c"], "yT");
        product.Attribute.Add(new Onnx.AttributeProto { Name = "transB", Type = Onnx.AttributeProto.Types.AttributeType.Int, I = 1 });
        g.Node.Add(product);
        g.Node.Add(Op("Transpose", ["yT"], "y"));
        g.Output.Add(Tensor("y", 1, "batch", 3));
        var fixture = new SharedInputFixture(m,
            [Values("x", 7, 4), Values("bias", 7, columnBias ? 1 : 3), Values("w", 3, 4)]);
        var stages = Plan(fixture, batches: 3, requested: 2);
        var expected = Inference.Run(m.ToByteArray(), fixture.Inputs)["y"].AsTensor<float>();
        var result = Enumerable.Range(0, 3).SelectMany(index =>
        {
            var sliced = InferenceTensors.Slice(fixture.Inputs, index, 3, stages[0].SliceInputNames).ToArray();
            return Inference.Compare(m.ToByteArray(), stages, sliced)["y"].AsTensor<float>().ToArray();
        });
        Assert.Equal(expected.ToArray(), result);

        static NamedOnnxValue Values(string name, int rows, int width) =>
            Input(name, Enumerable.Range(0, rows * width).Select(i => (i % 5 - 2) / 4f).ToArray(), rows, width);
    }

    [Theory]
    [InlineData("contracted")]
    [InlineData("two-axes")]
    [InlineData("biased")]
    [InlineData("prefix")]
    public void ProjectionCannotHideASecondSampleAxis(string reason)
    {
        var model = Model();
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", 4));
        g.Input.Add(Tensor("w", 1, 4, 4));
        var x = Input("x", new float[16], 4, 4);
        var w = Input("w", new float[16], 4, 4);
        var feeds = new List<NamedOnnxValue> { x, w };
        switch (reason)
        {
            case "contracted":
                g.Node.Add(Op("MatMul", ["w", "x"], "y"));
                break;
            case "two-axes":
                g.Node.Add(Op("Transpose", ["x"], "t"));
                g.Node.Add(Op("MatMul", ["x", "t"], "y"));
                break;
            case "biased":
                g.Input.Add(Tensor("c", 1, 4, 1));
                feeds.Add(Input("c", new float[4], 4, 1));
                g.Node.Add(Op("Gemm", ["x", "w", "c"], "y"));
                break;
            case "prefix":
                g.Input[0] = Tensor("x", 1, "batch", 1, 4);
                g.Input[1] = Tensor("w", 1, 4, 4, 1);
                feeds[0] = Input("x", new float[16], 4, 1, 4);
                feeds[1] = Input("w", new float[16], 4, 4, 1);
                g.Node.Add(Op("MatMul", ["x", "w"], "y"));
                break;
        }
        g.Output.Add(reason == "prefix" ? Tensor("y", 1, "batch", 1, 1) : Tensor("y", 1, "batch", 4));
        var fixture = new SharedInputFixture(model, feeds.ToArray());
        Assert.Throws<NotSupportedException>(() => Plan(fixture, batches: 3));
        Assert.Equal(1, Assert.Single(Plan(fixture)).MicroBatchCount);
    }

    private static CompiledOnnxStage[] Plan(SharedInputFixture fixture, int batches = 1, int requested = 0,
        bool tensor = false, bool grant = true) => Compiler.CompileSource(fixture.Model.ToByteArray(), fixture.Inputs,
            0, null, requested, default, batches, Devices, Limits, tensorParallel: tensor, canReplicateInputs: grant).ToArray();
}
