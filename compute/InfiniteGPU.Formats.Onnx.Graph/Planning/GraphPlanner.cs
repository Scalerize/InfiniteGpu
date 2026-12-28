using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Plan a validated graph against one immutable snapshot of the available capacity.</summary>
internal static class GraphPlanner
{
    internal static PartitionGraph Plan(ModelProto model, IReadOnlyDictionary<string, TensorLayout> inputs,
        StageBudget budget, int requestedStageCount, OnnxWeights weights, long sourceBytes, CancellationToken token,
        int microBatchCount = 1, bool tensorParallel = false, bool canReplicateInputs = false,
        IRuntimeKernels? target = null)
    {
        if (requestedStageCount is < 0 or > StagePlanner.MaxStages)
            throw new ArgumentOutOfRangeException(nameof(requestedStageCount));
        OnnxGraph graph;
        try { graph = new OnnxGraph(model, inputs, weights, token, target: target); }
        catch (ArgumentException error) when (microBatchCount > 1)
        {
            // A fixed slice can match the partial layout by coincidence while
            // violating the full batch's symbolic shape. Never emit that plan.
            throw new NotSupportedException("The graph does not preserve the full batch shape.", error);
        }
        MicroBatches.InputSet? batch = null;
        if (microBatchCount != 1)
        {
            batch = MicroBatches.Inspect(graph, inputs, canReplicateInputs, budget.Gradients, token);
            if (budget.Gradients != null && budget.MaxGradientContributionBytes is { } maximum &&
                SgdMicroBatchDto.WireBytes(graph.Results.Sum(edge => edge.Layout.ByteCount)) > maximum)
                throw new NotSupportedException("The aggregated gradients exceed the transfer limit for one micro-batch.");
            (graph, inputs) = batch.Partition(microBatchCount, token);
        }
        var plan = Fit(graph, inputs, budget, requestedStageCount, sourceBytes, token, microBatchCount, tensorParallel);
        if (requestedStageCount == 0 && !tensorParallel && microBatchCount == 1 && budget.MaxAutoMicroBatches > 1)
            plan = new AutomaticBatches(graph, inputs, budget, token, canReplicateInputs).Select(plan, sourceBytes);
        else if (plan != null)
        {
            plan.MicroBatchCount = microBatchCount;
            plan.SliceInputNames = batch?.SliceInputNames;
        }
        return plan ?? throw new StagePlanner(graph, budget, requestedStageCount, token).NoPlan();
    }

    internal static PartitionGraph? Fit(OnnxGraph graph, IReadOnlyDictionary<string, TensorLayout> inputs,
        StageBudget budget, int requestedStageCount, long sourceBytes, CancellationToken token, int microBatchCount,
        bool tensorParallel)
    {
        if (tensorParallel)
            return new ProjectionPlanner(graph, budget, requestedStageCount == 0 ? 2 : requestedStageCount, token)
                .PlanTensorBranches(inputs, microBatchCount);
        var portable = ProjectionPlanner.PortableAttention(graph, inputs, budget, microBatchCount, token);
        var planner = new StagePlanner(portable, budget, requestedStageCount, token);
        var layers = planner.TryPlan(sourceBytes);
        int terminal = portable.Results[0].Producer;
        if (budget.AllowIterationReuse && (layers == null || terminal >= 0 &&
            portable.Nodes[terminal].Work >= portable.TotalWork / 2) &&
            planner.TryIterationGroups(inputs, microBatchCount) is { } intervals)
            return intervals;
        if (layers != null && (requestedStageCount != 0 || budget.Count == 1 ||
            layers.Nodes.Count == 1 && !budget.CompareWholeAndBranches))
            return layers;
        var projections = new ProjectionPlanner(graph, budget, requestedStageCount, token);
        return layers == null
            ? projections.TryPlan(inputs, microBatchCount)
            : projections.Optimize(layers, inputs, microBatchCount);
    }
}
