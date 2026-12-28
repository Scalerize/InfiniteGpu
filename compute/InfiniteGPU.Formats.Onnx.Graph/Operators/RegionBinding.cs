using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using global::Onnx;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Bind the validated ONNX ports to the same single-assignment program as an ATen invocation.
/// Input order is explicit. The dependency list used for scheduling cannot represent repeated operands.</summary>
internal sealed record RegionBinding(Region Program, ImmutableArray<TensorEdge> Inputs,
    ImmutableArray<TensorEdge> Projections)
{
    internal static RegionBinding? TryBind(OnnxGraph graph, long tensorBudget, CancellationToken token,
        IReadOnlyList<string>? inputOrder = null)
    {
        token.ThrowIfCancellationRequested();
        if (tensorBudget <= 0 || graph.HasVariableSize || graph.Nodes.Length is 0 or > Region.MaximumSteps ||
            graph.Results.Length is 0 or > Region.MaximumOutputs || graph.MutableOutputs is { Count: > 0 } ||
            graph.Model.Graph.SparseInitializer.Count != 0) return null;
        try
        {
            return Bind(graph, tensorBudget, token, inputOrder);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or
            ArgumentException or OverflowException)
        {
            // The native graph can admit shapes and operators outside the portable subset.
            return null;
        }
    }

    private static RegionBinding? Bind(OnnxGraph graph, long tensorBudget, CancellationToken token,
        IReadOnlyList<string>? inputOrder)
    {
        var external = new List<TensorEdge>();
        var port = new Dictionary<string, int>(StringComparer.Ordinal);
        IEnumerable<string> ordered = inputOrder ?? graph.Model.Graph.Input.Select(static x => x.Name);
        foreach (var name in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (external.Count == Region.MaximumInputs || !graph.TryResolve(name, out var edge) ||
                edge.Producer >= 0 || !port.TryAdd(name, external.Count)) return null;
            external.Add(edge);
        }

        // Gather all parameters before indexing any intermediate. A weight may first
        // appear on the last node or serve several ports of the same expression.
        var calls = new List<(Operation Source, PortableOperation Operation, TensorEdge[] Operands, TensorEdge Output)>(
            graph.Nodes.Length);
        int arguments = 0;
        for (int i = 0; i < graph.Nodes.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var step = graph.Nodes[i];
            if (step.Outputs.Length == 0 || step.Outputs.Length > Region.MaximumSteps - calls.Count ||
                step.Outputs.Any(v => v.Layout.HasVariableSize)) return null;
            var node = graph.Model.Graph.Node[step.SourceIndex];
            if (node.Input.Count > 65536 - arguments) return null;
            var control = step.Contract?.Effects == OperatorEffects.ControlFlow
                ? ControlBinding.TryBind(graph, step, tensorBudget, token) : null;
            if ((control?.Operation ?? step.Semantics) is not { } operation) return null;
            var operands = control?.Operands.ToArray() ?? ResolveOperands(graph, node, operation, external);
            if (operands == null || operands.Length > (65536 - arguments) / step.Outputs.Length) return null;
            arguments += operands.Length * step.Outputs.Length;
            foreach (var edge in operands)
            {
                if (edge.Producer >= 0 || port.ContainsKey(edge.Name)) continue;
                if (external.Count == Region.MaximumInputs ||
                    edge.Producer != TensorEdge.Weight && inputOrder != null) return null;
                port.Add(edge.Name, external.Count);
                external.Add(edge);
            }
            if (step.Outputs.Length == 1) calls.Add((step, operation, operands, step.Outputs[0]));
            else
            {
                if (ProjectionsOf(step, node, operation, operands, token) is not { } outputs) return null;
                for (int p = 0; p < outputs.Length; ++p)
                    calls.Add((step, outputs[p], operands, step.Outputs[p]));
            }
        }

        if (external.Count == 0) return null;
        var steps = new RegionStep[calls.Count];
        for (int i = 0; i < calls.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var step = calls[i].Source;
            var inputs = ImmutableArray.CreateBuilder<int>(calls[i].Operands.Length);
            foreach (var edge in calls[i].Operands)
            {
                if (!port.TryGetValue(edge.Name, out int index)) return null;
                inputs.Add(index);
            }
            steps[i] = new(calls[i].Operation, inputs.MoveToImmutable())
            {
                SourceIndex = step.SourceIndex,
                Contract = step.Contract
            };
            if (!port.TryAdd(calls[i].Output.Name, external.Count + i)) return null;
        }
        var results = new int[graph.Results.Length];
        for (int i = 0; i < results.Length; ++i)
            if (!port.TryGetValue(graph.Results[i].Name, out results[i])) return null;
        var region = new Region(external.Select(Spec).ToArray(), steps, results, tensorBudget, token,
            external.Select(static edge => edge.Role).ToArray());
        for (int i = 0; i < steps.Length; ++i)
            if (!region.Values[external.Count + i].Matches(Spec(calls[i].Output))) return null;
        return new(region, [.. external], [.. calls.Select(c => c.Output)]);
    }

    // One dense value per projection, in source order. The common compiler pairs the adjacent
    // projections of one source operator and executes its shared computation once.
    private static PortableOperation[]? ProjectionsOf(Operation step, NodeProto node, PortableOperation first,
        TensorEdge[] operands, CancellationToken token)
    {
        if (first is RankedSelection { Indices: false } selection && step.Outputs.Length == 2)
            return [selection, selection.IndexResult()];
        if (first is DynamicQuantization { Output: QuantizedPort.Values } quantization && step.Outputs.Length == 3)
            return [quantization, new DynamicQuantization(QuantizedPort.Scale), new DynamicQuantization(QuantizedPort.ZeroPoint)];

        var results = new PortableOperation[step.Outputs.Length];
        if (first is RecurrentLayer layer)
        {
            int p = 0;
            for (int slot = 0; slot < node.Output.Count; ++slot)
            {
                if (node.Output[slot].Length == 0) continue;
                if (p >= results.Length || step.Outputs[p].Name != node.Output[slot]) return null;
                results[p++] = layer.Select((RecurrentOutput)slot);
            }
            return p == results.Length ? results : null;
        }

        // SplitCall validated the complete partition against the immutable sizes. Use the
        // inferred extents once to build sibling slices, including a shorter final chunk.
        if (node.OpType != "Split" || operands.Length != 1 || first is not SliceOperation slice ||
            slice.Axes.Length != 1 || slice.Starts[0] != 0 || slice.Steps[0] != 1) return null;
        int axis = checked((int)slice.Axes[0]);
        long position = 0;
        for (int p = 0; p < results.Length; ++p)
        {
            token.ThrowIfCancellationRequested();
            var shape = step.Outputs[p].Layout.Dimensions;
            if (shape.Length != slice.Rank || shape[axis] <= 0) return null;
            long end = checked(position + shape[axis]);
            if (p == 0 && end != slice.Ends[0]) return null;
            results[p] = p == 0 ? slice : new SliceOperation(slice.Rank, [position], [end], [axis], [1]);
            position = end;
        }
        return position == operands[0].Layout.Dimensions[axis] ? results : null;
    }

    private static TensorSpec Spec(TensorEdge edge) =>
        new((ScalarType)edge.Layout.ElementType, edge.Layout.Dimensions);

    private static TensorEdge[]? ResolveOperands(OnnxGraph graph, NodeProto node, PortableOperation operation,
        IReadOnlyList<TensorEdge> external)
    {
        // Only discard parameters already validated and folded by OnnxOperations.Normalize.
        // Overridable initializers and live shape tensors never qualify for that conversion.
        if (node.OpType is "Constant" or "Range" or "RandomNormal" or "RandomUniform")
        {
            var anchor = external.Count > 0 ? external[0] :
                node.Input.Count > 0 && graph.TryResolve(node.Input[0], out var first) ? first : null;
            return anchor != null && operation.Accepts(1) ? [anchor] : null;
        }
        var result = new List<TensorEdge>(node.Input.Count);
        for (int i = 0; i < node.Input.Count; ++i)
        {
            string name = node.Input[i];
            if (name.Length == 0 || i > 0 && IsParameter(node.OpType, i)) continue;
            if (!graph.TryResolve(name, out var edge)) return null;
            result.Add(edge);
        }
        return operation.Accepts(result.Count) ? [.. result] : null;
    }

    private static bool IsParameter(string name, int slot) => name switch
    {
        "OneHot" or "AffineGrid" => slot == 1,
        "Reshape" or "Unsqueeze" or "Squeeze" or "Expand" or "Slice" or "Pad" or "CenterCropPad" or "Resize" or
        "Upsample" or "TopK" or "Split" or "Tile" or "CumSum" or "CumProd" or "Trilu" or "Col2Im" => true,
        _ => name.StartsWith("Reduce", StringComparison.Ordinal)
    };
}
