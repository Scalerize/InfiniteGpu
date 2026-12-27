using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class LargeGraphTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void TheOnlyTwoStageCutCanPrecedeTheLastAdmissibleExpansion(int requested)
    {
        const int boundary = 4595;
        var model = ExpandedTail(boundary);
        var graph = Analyze(model);
        var window = new StageWindow(graph);
        window.Measure(boundary, graph.Nodes.Length);
        long capacity = window.Required;
        window.Measure(0, boundary + 1);
        Assert.True(window.Required <= capacity);
        window.Measure(boundary + 1, graph.Nodes.Length);
        Assert.True(window.Required > capacity);
        window.Measure(boundary - 1, graph.Nodes.Length);
        Assert.True(window.Required > capacity);

        var plan = new StagePlanner(graph, new StageBudget(capacity), requested, default).Plan(model.CalculateSize());
        Assert.Equal(2, plan.Nodes.Count);
        Assert.Equal(boundary, plan.Nodes[1].StartNodeIndex);
        Assert.All(plan.Nodes, part => Assert.InRange(part.EstimatedMemoryBytes, 1, capacity));
    }

    [Fact]
    public void ReversePassAgreesWithDirectMeasurementsAcrossBranchesAndSharedInputs()
    {
        var random = new Random(9329);
        for (int pass = 0; pass < 24; pass++)
        {
            var model = Model("branches");
            var g = model.Graph;
            g.Input.Add(Tensor("x0", 1, 1));
            g.Initializer.Add(new TensorProto { Name = "b", DataType = 1, Dims = { 1 }, FloatData = { 0.5f } });
            int count = random.Next(8, 96);
            for (int i = 1; i <= count; i++)
            {
                string other = i % 4 == 0 ? "b" : $"x{random.Next(i)}";
                g.Node.Add(Op("Add", [$"x{i - 1}", other], $"x{i}"));
                if (i == count || random.Next(7) == 0) g.Output.Add(Tensor($"x{i}", 1, 1));
                else g.ValueInfo.Add(Tensor($"x{i}", 1, 1));
            }
            if (pass % 2 == 0) g.Output.Add(Tensor("x0", 1, 1));
            if (pass % 3 == 0) g.Output.Add(Tensor("b", 1, 1));
            VerifySuffixes(Analyze(model));
        }

        VerifySuffixes(Analyze(ExpandedTail(7)));
    }

    private static void VerifySuffixes(OnnxGraph graph)
    {
        var limits = new StageLimits(32, 24);
        var suffix = new StageWindow(graph, limits);
        var direct = new StageWindow(graph, limits);
        suffix.StartSuffix();
        for (int start = graph.Nodes.Length - 1; start >= 0; start--)
        {
            suffix.Prepend();
            direct.Measure(start, graph.Nodes.Length);
            Assert.Equal(direct.Work, suffix.Work);
            Assert.Equal(direct.WireBytes, suffix.WireBytes);
            Assert.Equal(direct.RuntimePeak, suffix.RuntimePeak);
            Assert.Equal(direct.FeedBytes, suffix.FeedBytes);
            Assert.Equal(direct.OutputBytes, suffix.OutputBytes);
            Assert.Equal(direct.Incoming, suffix.Incoming);
            Assert.Equal(direct.Outgoing, suffix.Outgoing);
            Assert.Equal(direct.FitsTransfer(), suffix.FitsTransfer());
            Assert.Equal(direct.FitsTransfer(repeat: true), suffix.FitsTransfer(repeat: true));
            Assert.Equal(direct.TransferBytes, suffix.TransferBytes);
            Assert.Equal(direct.Required, suffix.Required);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    public void ExpensiveLeadingStepsDoNotHideAFeasibleFinalWindow(int requested, int leading)
    {
        const int boundary = 4595;
        var model = ExpandedTail(boundary);
        string previous = "x0";
        for (int i = 0; i < leading; i++)
        {
            model.Graph.Initializer.Add(new TensorProto
            {
                Name = $"w{i}", DataType = 1, Dims = { 76000 }, RawData = ByteString.CopyFrom(new byte[76000 * sizeof(float)])
            });
            model.Graph.Node.Insert(i * 2, Op("Add", [previous, $"w{i}"], $"wide{i}"));
            model.Graph.Node.Insert(i * 2 + 1, Op("ReduceMean", [$"wide{i}"], $"seed{i}"));
            model.Graph.ValueInfo.Add(Tensor($"wide{i}", 1, 76000));
            model.Graph.ValueInfo.Add(Tensor($"seed{i}", 1, 1));
            previous = $"seed{i}";
        }
        model.Graph.Node[leading * 2].Input[0] = previous;
        var graph = Analyze(model);
        var window = new StageWindow(graph);
        int start = boundary + leading * 2;
        window.Measure(start, graph.Nodes.Length);
        long capacity = window.Required;
        var plan = new StagePlanner(graph, new StageBudget(capacity), requested, default).Plan(model.CalculateSize());
        Assert.Equal(leading + 2, plan.Nodes.Count);
        Assert.Equal(start, plan.Nodes[^1].StartNodeIndex);
        Assert.All(plan.Nodes, part => Assert.InRange(part.EstimatedMemoryBytes, 1, capacity));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void TheOnlyFeasibleInteriorCutCanBeAbsentFromBothGreedyPasses(int requested)
    {
        const int boundary = 4595;
        var model = ExpandedTail(boundary);
        var g = model.Graph;
        g.ValueInfo.Add(g.Output.Single());
        g.Output.Clear();
        g.Initializer.Add(new TensorProto
        {
            Name = "last", DataType = 1, Dims = { 80000 }, RawData = ByteString.CopyFrom(new byte[80000 * sizeof(float)])
        });
        g.Node.Add(Op("Add", ["result", "last"], "final"));
        g.Node.Add(Op("ReduceMean", ["final"], "done"));
        g.ValueInfo.Add(Tensor("final", 1, 80000));
        g.Output.Add(Tensor("done", 1, 1));
        var graph = Analyze(model);
        var window = new StageWindow(graph);
        window.Measure(boundary, boundary + 5);
        long capacity = window.Required;
        var plan = new StagePlanner(graph, new StageBudget(capacity), requested, default).Plan(model.CalculateSize());
        Assert.Equal(3, plan.Nodes.Count);
        Assert.Equal(boundary, plan.Nodes[1].StartNodeIndex);
        Assert.Equal(boundary + 5, plan.Nodes[2].StartNodeIndex);
        Assert.All(plan.Nodes, part => Assert.InRange(part.EstimatedMemoryBytes, 1, capacity));
    }

    [Theory]
    [InlineData(1024, 8)]
    [InlineData(32768, 0)]
    public void LargeChainsRespectTheBudgetWithoutLosingOperations(int operations, int requested)
    {
        var model = Chain(operations);
        var graph = new OnnxGraph(model, TensorLayout.ReadInputs([Input("x0", new float[64], 1, 64)]),
            new OnnxWeights(null), default);
        int target = requested == 0 ? 32 : requested;
        int length = operations / target;
        long capacity = 0;
        var window = new StageWindow(graph);
        for (int i = 0; i < operations; i += length)
        {
            window.Measure(i, i + length);
            capacity = Math.Max(capacity, window.Required);
        }

        var budget = new StageBudget(capacity, [new(capacity, 64L << 20), new(16 * capacity, (64L << 20) - 1)]);
        var plan = new StagePlanner(graph, budget, requested, default).Plan(model.CalculateSize());
        Assert.InRange(plan.Nodes.Count, requested == 0 ? 2 : requested, target);
        int next = 0;
        foreach (var part in plan.Nodes)
        {
            Assert.Equal(next, part.StartNodeIndex);
            Assert.Equal(1, budget.Eligible(part.EstimatedMemoryBytes, part.SerializedBytes));
            next = part.EndNodeIndex;
        }
        Assert.Equal(operations, next);
    }

    private static OnnxGraph Analyze(ModelProto model) =>
        new(model, TensorLayout.ReadInputs([Input("x0", new[] { 1f }, 1)]), new OnnxWeights(null), default);

    private static ModelProto ExpandedTail(int boundary)
    {
        const int width = 65536;
        var model = Model("expand");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x0", 1, 1));
        for (int i = 1; i <= boundary; i++)
        {
            graph.Node.Add(Op("Relu", [$"x{i - 1}"], $"x{i}"));
            graph.ValueInfo.Add(Tensor($"x{i}", 1, 1));
        }
        graph.Initializer.Add(new TensorProto { Name = "n", DataType = 7, Dims = { 1 }, Int64Data = { width } });
        graph.Initializer.Add(new TensorProto { Name = "m", DataType = 7, Dims = { 1 }, Int64Data = { 2 * width } });
        graph.Initializer.Add(new TensorProto
        {
            Name = "bias", DataType = 1, Dims = { width }, RawData = ByteString.CopyFrom(new byte[width * sizeof(float)])
        });
        graph.Node.Add(Op("Expand", [$"x{boundary}", "n"], "expanded"));
        graph.Node.Add(Op("Add", ["expanded", "bias"], "shifted"));
        graph.Node.Add(Op("ReduceMean", ["shifted"], "avg"));
        graph.Node.Add(Op("Expand", ["avg", "m"], "large"));
        graph.Node.Add(Op("ReduceMean", ["large"], "result"));
        graph.ValueInfo.Add(Tensor("expanded", 1, width));
        graph.ValueInfo.Add(Tensor("shifted", 1, width));
        graph.ValueInfo.Add(Tensor("avg", 1, 1));
        graph.ValueInfo.Add(Tensor("large", 1, 2 * width));
        graph.Output.Add(Tensor("result", 1, 1));
        return model;
    }
}
