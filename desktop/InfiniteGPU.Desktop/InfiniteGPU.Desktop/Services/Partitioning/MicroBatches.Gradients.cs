using System;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    // B = local sample count. Ordinary row-wise data has degree zero in B.
    // The adjoint of a mean contributes 1/B per row. Only a sum or contraction
    // over that exact row axis turns such values into an exchangeable mean.
    private static Flow Backward(OnnxGraph graph, Flow[] flow, NodeProto op, TensorEdge output)
    {
        TensorEdge Edge(int i) => graph[op.Input[i]];
        Flow Input(int i) => flow[Edge(i).Id];
        bool Has(int i) => i < op.Input.Count && op.Input[i].Length > 0;
        var a = Input(0);
        int rank = Edge(0).Layout.Dimensions.Length;
        bool fixedRest = op.Input.Skip(1).All(name => name.Length == 0 || flow[graph[name].Id] == default);
        bool hasAverage = op.Input.Any(name => name.Length > 0 && flow[graph[name].Id].Kind == Kind.Average);
        bool scaled = op.Input.Any(name => name.Length > 0 && flow[graph[name].Id].BatchPower != 0);

        switch (op.OpType)
        {
            case "Identity": return a;
            case "Shape" or "Size" when a.Kind == Kind.Average:
                return default;
            case "Size" when a.Kind == Kind.Data:
                return new(Kind.Independent, 0, 1);
            case "Shape" when a.Kind == Kind.Data:
                return Propagate(graph, flow, op, output);
            case "CastLike" or "Cast" when op.OpType == "CastLike" || scaled || hasAverage ||
                a.Kind == Kind.Length && rank == 0 && output.Layout.ElementType is 1 or 10 or 11 or 16:
                // The second input of CastLike contributes only a dtype.
                if (a.Kind == Kind.Length && rank == 0) a = new(Kind.Independent, 0, 1);
                if (a.Kind is not (Kind.Independent or Kind.Data or Kind.Average) ||
                    (a.BatchPower != 0 || a.Kind == Kind.Average) && output.Layout.ElementType is not (1 or 10 or 11 or 16))
                    throw Unsupported();
                return a;
            case "OneHot" when a == new Flow(Kind.Data, 0) && fixedRest:
                int axis = Axis(op.Attribute.FirstOrDefault(x => x.Name == "axis")?.I ?? -1, rank + 1);
                return new(Kind.Data, axis == 0 ? 1 : 0);
            case "SoftmaxCrossEntropyLoss":
                if (!MeanReduction(op) || a != new Flow(Kind.Data, 0) || a != Input(1) ||
                    rank < 2 || Edge(1).Layout.Dimensions.Length != rank - 1) throw Unsupported();
                return op.Output[0] == output.Name ? new(Kind.Average, 0) : a;
            case "ReduceMean" when MeanReduction(op):
                if (a.Kind != Kind.Data || a.BatchPower != 0) throw Unsupported();
                return new(Kind.Average, 0);
        }

        if (hasAverage) return LinearMean(graph, flow, op);
        if (op.OpType == "ReduceSum" && a.Kind == Kind.Data && fixedRest && a.BatchPower == -1)
        {
            var axes = Has(1) ? Edge(1).Layout.Integers ?? throw Unsupported() :
                op.Attribute.FirstOrDefault(x => x.Name == "axes")?.Ints.ToArray();
            if (axes is not { Length: > 0 } ? !op.Attribute.Any(x => x.Name == "noop_with_empty_axes" && x.I != 0) :
                axes.Any(value => Axis(value, rank) == a.Position))
                return new(Kind.Average, 0);
        }

        if (op.OpType is "Mul" or "Div" && (scaled || a.Kind == Kind.Length || Input(1).Kind == Kind.Length))
            return Scale(graph, flow, op, output);

        if (!scaled) return Propagate(graph, flow, op, output);
        switch (op.OpType)
        {
            case "Where" when a.BatchPower == 0:
                // ReLU and leaky ReLU adjoints select between two gradients,
                // or between a gradient and a provably zero tensor.
                for (int i = 1; i <= 2; i++)
                    if (Input(i) is not { Kind: Kind.Data, BatchPower: -1 } && !IsZero(graph, Edge(i)))
                        throw Unsupported();
                break;
            case "ScatterND":
                return ScatterAdjoint(graph, flow, op);
            case "Conv" when a.Kind == Kind.Data && a.Position == 1:
                // The filter adjoint cross-correlates all samples as channels.
                // Grouped correlation would aggregate only a subset of rows.
                if (op.Input.Count != 2 || Input(1) is not { Kind: Kind.Data, Position: 1 } ||
                    a.BatchPower + Input(1).BatchPower != -1 ||
                    op.Attribute.Any(x => x.Name == "group" && x.I != 1)) throw Unsupported();
                return new(Kind.Average, 0);
            case "Conv" or "ConvTranspose" when a == new Flow(Kind.Data, 0, -1) &&
                fixedRest && !Has(2):
                return a;
            case "Expand" when a == new Flow(Kind.Independent, 0, -1) && Input(1).Kind == Kind.Length:
                return Propagate(graph, flow, op, output) with { BatchPower = -1 };
            case "MatMul" or "Gemm":
                return AdjointProduct(graph, flow, op, output);
            case "Add" or "Sub" or "Sum" or "Concat" when a.Kind == Kind.Data && a.BatchPower == -1 &&
                op.Input.All(name => flow[graph[name].Id] is { Kind: Kind.Data, BatchPower: -1 }):
                break;
            case "Reshape" when a is { Kind: Kind.Data, BatchPower: -1 } && Input(1).Kind == Kind.Length:
                break;
            case "Transpose" or "Neg" or "ReduceSum" or "ReduceMean" or "Split" or "Slice" or "Unsqueeze"
                or "Squeeze" or "Gather" or "Expand" or "Reshape" or "Flatten"
                when a.Kind == Kind.Data && a.BatchPower == -1 && fixedRest:
                break;
            case "Reshape" or "Unsqueeze" or "Squeeze" when a.Kind == Kind.Independent && fixedRest &&
                TensorLayout.Elements(output.Layout.Dimensions) == 1:
                return a;
            default: throw Unsupported();
        }
        var result = Propagate(graph, flow, op, output);
        return result.Kind == Kind.Data ? result with { BatchPower = -1 } : throw Unsupported();
    }

    // Gather(axis != batch) has a ScatterND adjoint. Exporters transpose the
    // selected coordinates to the front and preserve the batch in the suffix.
    private static Flow ScatterAdjoint(OnnxGraph graph, Flow[] flow, NodeProto op)
    {
        var target = graph[op.Input[0]];
        var indices = graph[op.Input[1]];
        var updates = graph[op.Input[2]];
        var destination = flow[target.Id];
        var source = flow[updates.Id];
        var dims = indices.Layout.Dimensions;
        if (destination.Kind != Kind.Data || destination.BatchPower != 0 || !IsZero(graph, target) ||
            source is not { Kind: Kind.Data, BatchPower: -1 } || flow[indices.Id] != default ||
            dims.Length == 0 || dims[^1] < 1 || dims[^1] > destination.Position ||
            source.Position != dims.Length - 1 + destination.Position - dims[^1] ||
            !op.Attribute.Any(x => x.Name == "reduction" && x.S.Span.SequenceEqual("add"u8))) throw Unsupported();
        return destination with { BatchPower = -1 };
    }

    private static bool IsZero(OnnxGraph graph, TensorEdge value)
    {
        for (int depth = 0; depth < 16; depth++)
        {
            if (value.Producer == TensorEdge.GraphInput) return false;
            var producer = value.Producer < 0 ? null : graph.Model.Graph.Node[graph.Nodes[value.Producer].SourceIndex];
            if (producer == null || producer.OpType == "Constant")
                return value.Layout.Reals is [0] || value.Layout.Integers is [0];
            if (producer.OpType is not ("Cast" or "CastLike" or "Identity" or "Expand" or "Reshape" or
                "Transpose" or "Unsqueeze" or "Squeeze")) return false;
            value = graph[producer.Input[0]];
        }
        return false;
    }

    private static bool MeanReduction(NodeProto op) =>
        TrainingMeanLoss.Accepts(op.Domain, op.OpType, op.Input.Count, op.Attribute.Select(attribute =>
            (attribute.Name, attribute.I, attribute.S.Memory)));

    private static Flow Scale(OnnxGraph graph, Flow[] flow, NodeProto op, TensorEdge output)
    {
        var left = graph[op.Input[0]];
        var right = graph[op.Input[1]];
        Flow Factor(TensorEdge input)
        {
            var f = flow[input.Id];
            if (f.Kind == Kind.Length && input.Layout.Dimensions.Length == 0) return new(Kind.Independent, 0, 1);
            return f.Kind is Kind.Independent or Kind.Data ? f : throw Unsupported();
        }
        var a = Factor(left);
        var b = Factor(right);
        bool divide = op.OpType == "Div";
        int power = divide ? a.BatchPower - b.BatchPower : a.BatchPower + b.BatchPower;
        // Integer division by a sample count is not a homogeneous operation.
        if (power is < -1 or > 1 || divide && output.Layout.ElementType is not (1 or 10 or 11 or 16) &&
            (b.BatchPower != 0 || right.Layout.Integers is not [1])) throw Unsupported();
        if (a.Kind == Kind.Independent && b.Kind == Kind.Independent)
            return new(Kind.Independent, 0, power);
        if (power > 0 || divide && b.BatchPower < 0 ||
            flow[left.Id].Kind == Kind.Length || flow[right.Id].Kind == Kind.Length) throw Unsupported();
        return Propagate(graph, flow, op, output) with { BatchPower = power };
    }

    private static Flow AdjointProduct(OnnxGraph graph, Flow[] flow, NodeProto op, TensorEdge output)
    {
        var left = graph[op.Input[0]];
        var right = graph[op.Input[1]];
        var a = flow[left.Id];
        var b = flow[right.Id];
        if (a.BatchPower + b.BatchPower != -1) throw Unsupported();
        bool Transposed(string name) => op.OpType == "Gemm" &&
            op.Attribute.FirstOrDefault(x => x.Name == name)?.I == 1;
        if (a.Kind is Kind.Data or Kind.PackedRows && b.Kind == a.Kind &&
            ProjectionPartition.TryResolve(graph.Schema(op), left.Layout.Dimensions.Length, right.Layout.Dimensions.Length,
                Transposed("transA"), Transposed("transB"), ProjectionAxis.Contracted, out var axes) &&
            a.Position == axes.InputAxis && b.Position == axes.WeightAxis &&
            left.Layout.Dimensions[a.Position] == right.Layout.Dimensions[b.Position] &&
            (op.Input.Count == 2 || op.Input[2].Length == 0 || flow[graph[op.Input[2]].Id] == default))
            return new(Kind.Average, 0);
        if (a.Kind == Kind.PackedRows || b.Kind == Kind.PackedRows ||
            op.Input.Count > 2 && op.Input[2].Length != 0) throw Unsupported();
        return Projection(graph, flow, op, output) with { BatchPower = -1 };
    }

    // After aggregation no path may feed the mean back into a row. A fixed
    // reshape, a transpose or an affine combination of means remains a mean.
    private static Flow LinearMean(OnnxGraph graph, Flow[] flow, NodeProto op)
    {
        int means = 0;
        int first = -1;
        for (int i = 0; i < op.Input.Count; ++i)
        {
            if (op.Input[i].Length == 0) continue;
            var state = flow[graph[op.Input[i]].Id];
            if (state == default) continue;
            if (state.Kind != Kind.Average) throw Unsupported();
            if (means++ == 0) first = i;
        }
        bool linear = op.OpType switch
        {
            "Reshape" or "Transpose" or "Squeeze" or "Unsqueeze" or "Slice" or "Split" or "Neg" or "Div"
                => first == 0 && means == 1,
            "Mul" or "MatMul" => means == 1,
            "Concat" or "Sum" or "Add" or "Sub" => true,
            _ => false
        };
        return linear ? new(Kind.Average, 0) : throw Unsupported();
    }
}
