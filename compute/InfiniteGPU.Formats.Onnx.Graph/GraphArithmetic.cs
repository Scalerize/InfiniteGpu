using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>One arithmetic model for the submitting PC, individual fragments and the isolated worker.</summary>
internal static partial class GraphArithmetic
{
    internal static bool Measured(string name) =>
        name is "MatMul" or "Gemm" or "Conv" or "ConvTranspose" or "Attention" or "LSTM" or "RNN" or "GRU";

    internal static (double Operations, Fp32Workload Arithmetic) Measure(OnnxGraph graph, ReadOnlySpan<Operation> nodes)
    {
        double operations = 0;
        Fp32Workload arithmetic = default;
        foreach (var step in nodes)
        {
            if (step.IsWeightPreparation || step.Inputs.Length == 0 || step.Outputs.Length == 0 ||
                step.Inputs[0].Layout.ElementType != (int)ScalarType.Float32) continue;
            if (step.Semantics is RecurrentLayer recurrent)
            {
                var projection = RecurrentWork(graph, step, recurrent);
                operations += projection.Work;
                if (operations < long.MaxValue)
                    arithmetic = arithmetic.Add(nameof(OperationKind.MatMul), projection.Products);
                continue;
            }
            if (step.Operator.Domain != "" || !Measured(step.Operator.Name)) continue;
            long work = ArithmeticWork(graph, step);
            if (work == 0) continue;
            operations += work;
            if (operations < long.MaxValue) arithmetic = arithmetic.Add(step.Operator.Name, work);
        }
        return (operations, operations < long.MaxValue ? arithmetic : default);
    }

    internal static GraphWorkloadDto? Describe(PartitionNode part)
    {
        if (part.Analysis is not { HasVariableSize: false } graph) return null;
        return Describe(graph, graph.Nodes.AsSpan(part.StartNodeIndex, part.EndNodeIndex - part.StartNodeIndex), part);
    }

    internal static GraphWorkloadDto? Describe(OnnxGraph graph) =>
        graph.HasVariableSize ? null : Describe(graph, graph.Nodes);

    private static GraphWorkloadDto? Describe(OnnxGraph graph, ReadOnlySpan<Operation> nodes, PartitionNode? part = null)
    {
        var (operations, arithmetic) = Measure(graph, nodes);
        if (operations is not (> 0 and < long.MaxValue) || arithmetic == default) return null;
        // Count each physical tensor once, including immutable inputs and activations
        // crossing a cut. Repeated operands count twice for work but share storage.
        long bytes = 0, weights = 0, feeds = 0, outputs = 0;
        int start = part?.StartNodeIndex ?? 0;
        var seen = new HashSet<int>();
        if (part == null)
        {
            foreach (var edge in graph.Values) if (!Include(edge)) return null;
            foreach (var edge in graph.Results) outputs += edge.Bytes;
        }
        else
        {
            foreach (var node in nodes)
            {
                foreach (var edge in node.Inputs) if (!Include(edge)) return null;
                foreach (var edge in node.Outputs) if (!Include(edge)) return null;
            }
            // The final stage can forward an earlier output or an original input
            // that does not appear in any operation inside this cut.
            foreach (var name in part.InputNames)
                if (!graph.TryResolve(name, out var feed) || !Include(feed)) return null;
            foreach (var name in part.OutputNames)
            {
                if (!graph.TryResolve(name, out var output) || !Include(output) || outputs > long.MaxValue - output.Bytes)
                    return null;
                outputs += output.Bytes;
            }
        }
        var hint = new GraphWorkloadDto((long)operations, bytes, nodes.Length, arithmetic)
        {
            WeightBytes = weights, FeedBytes = feeds, OutputBytes = outputs
        };
        return hint.Valid ? hint : null;

        bool Include(TensorEdge edge)
        {
            if (!seen.Add(edge.Id)) return true;
            if (edge.Bytes < 0 || bytes > long.MaxValue - edge.Bytes) return false;
            bytes += edge.Bytes;
            if (edge.Producer == TensorEdge.Weight) weights += edge.Bytes;
            else if (edge.Producer < start) feeds += edge.Bytes;
            return true;
        }
    }

    private static (long Work, long Products) RecurrentWork(OnnxGraph graph, Operation step, RecurrentLayer op)
    {
        try
        {
            // Recover the logical input ports. Hidden and cell state may alias the same tensor.
            var ports = graph.Model.Graph.Node[step.SourceIndex].Input;
            var inputs = ports.Where(name => name.Length > 0).Select(name => graph[name].Layout)
                .Select(layout => new TensorSpec((ScalarType)layout.ElementType, layout.Dimensions)).ToArray();
            var execution = new RecurrentExecution(op, inputs);
            return (execution.Work, execution.Products);
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or OverflowException)
        {
            // A vendor-specific variant may still be executable by the original runtime.
            return default;
        }
    }

    private static long ArithmeticWork(OnnxGraph graph, Operation step)
    {
        // Liveness counts distinct edges. Arithmetic needs the original ports, including
        // repeated operands such as MatMul(X, X) or self-attention with shared keys.
        var ports = graph.Model.Graph.Node[step.SourceIndex].Input;
        if (ports.Count < 2 || ports[0].Length == 0 || ports[1].Length == 0) return 0;
        // Device selection must not narrow the admissible ONNX catalog. Use measured
        // families only for shapes that the common descriptor can represent.
        if (step.Outputs.Length == 1 && step.Semantics is { } op)
        {
            try
            {
                if (op is Attention attention)
                    return AttentionLayout.Resolve(attention, ports.Where(name => name.Length != 0)
                        .Select(name => Spec(graph[name])).ToArray()).Work(attention);
                var left = graph[ports[0]];
                var right = graph[ports[1]];
                if (op is Gemm or Convolution or TransposedConvolution or { Kind: OperationKind.MatMul } &&
                    left.Layout.Dimensions.Length >= (op is Gemm ? 2 : 1) && right.Layout.Dimensions.Length != 0)
                    return RegionWork.EstimateDense(op, Spec(left), Spec(right), Spec(step.Outputs[0]));
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or OverflowException) { }
        }
        // The partitioner counts byte-MACs for FP32, whereas matrix probes count two FLOPs per MAC.
        return step.Operator.Name is "MatMul" or "Gemm" or "Conv" &&
            step.Inputs.All(static edge => edge.Layout.ElementType == (int)ScalarType.Float32) &&
            step.Work is >= 2 and < (double)long.MaxValue ? (long)(step.Work / 2) : 0;

        static TensorSpec Spec(TensorEdge edge) => new((ScalarType)edge.Layout.ElementType, edge.Layout.Dimensions);
    }
}
