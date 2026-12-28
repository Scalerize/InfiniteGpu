using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using global::Onnx;
using AttributeKind = global::Onnx.AttributeProto.Types.AttributeType;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Bind only statically bounded, single-result controls. The original graph supplies
/// ordered arguments, including lexical captures that are not explicit ONNX operands.</summary>
internal sealed record ControlBinding(PortableOperation Operation, ImmutableArray<TensorEdge> Operands)
{
    internal static ControlBinding? TryBind(OnnxGraph graph, Operation step, long tensorBudget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (tensorBudget < 1 || step.Contract is not { Effects: OperatorEffects.ControlFlow,
                Partition: PartitionRule.Whole, Schema: { } schema } ||
            OnnxOperations.Kind(schema) is not { } kind || !ControlFlow.Supports(kind) ||
            step.Operator.Version < OnnxOperations.MinimumOpset ||
            step.Operator.Version > LibrarySchemas.Standard.LatestStandardOpset ||
            step.Outputs is not [{ Layout: { ElementType: 1, HasVariableSize: false } }]) return null;
        var node = graph.Model.Graph.Node[step.SourceIndex];
        if (node.Attribute.Any(a => a.G != null && (a.Type != AttributeKind.Graph ||
                a.G.Node.Count is 0 or >= Region.MaximumSteps || a.G.Initializer.Count != 0 ||
                a.G.SparseInitializer.Count != 0 || a.G.Node.Any(n => n.Attribute.Any(p => p.G != null || p.Graphs.Count != 0)))))
            return null;
        var ordered = ImmutableArray.CreateBuilder<TensorEdge>();
        try
        {
            if (kind == OperationKind.If)
            {
                ordered.Add(graph[node.Input[0]]);
                Region? Arm(string key)
                {
                    var arm = node.Attribute.Single(a => a.Name == key).G;
                    return Bind(ConditionalBranches.Inspect(graph, arm, 0, token), 0);
                }

                if (Arm("then_branch") is not { } yes || Arm("else_branch") is not { } no) return null;
                return new(ControlFlow.Choice(yes, no), ordered.ToImmutable());
            }

            var frame = BoundedIteration.Inspect(graph, node, 0, token);
            int rounds = checked((int)frame.Trips);
            if (frame.States != 1) return null;
            if (kind == OperationKind.Loop)
            {
                var count = graph[node.Input[0]];
                // Embed only an immutable scalar initializer. In particular a bounded
                // sample feed is not a permanent authority to run that many iterations.
                if (count is not { Producer: TensorEdge.Weight, Dense: { } } ||
                    graph.Model.Graph.Input.Any(port => port.Name == count.Name) ||
                    graph.MutableOutputs?.Contains(count.Name) == true) return null;
                bool condition = node.Input[1].Length > 0;
                if (condition) ordered.Add(graph[node.Input[1]]);
                ordered.Add(graph[node.Input[2]]);
                var loop = Bind(frame.Program, 3);
                return loop == null ? null : new(ControlFlow.Repeat(loop, rounds, condition), ordered.ToImmutable());
            }

            bool singleBatch = step.Operator.Version == 8;
            if (frame.InputAxes.Length != 1 || singleBatch && (frame.Batch != 1 || node.Input[0].Length != 0))
                return null;
            bool reverse = false;
            foreach (var attribute in node.Attribute)
            {
                if (attribute.Name == "body") continue;
                if (attribute is { Name: "num_scan_inputs", Type: AttributeKind.Int, I: 1 }) continue;
                if (!singleBatch && attribute is { Name: "scan_input_axes", Type: AttributeKind.Ints, Ints.Count: 1 })
                    continue;
                if (attribute.Name != (singleBatch ? "directions" : "scan_input_directions") ||
                    attribute.Type != AttributeKind.Ints || attribute.Ints is not [0 or 1]) return null;
                reverse = attribute.Ints[0] != 0;
            }
            ordered.Add(graph[node.Input[frame.Offset]]);
            ordered.Add(graph[node.Input[frame.Offset + 1]]);
            var scan = Bind(frame.Program, 2);
            return scan == null ? null : new(ControlFlow.Fold(scan, rounds,
                checked((int)frame.InputAxes[0]), reverse, singleBatch), ordered.ToImmutable());
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or OverflowException)
        {
            // The original, independently admitted ONNX path remains authoritative.
            return null;
        }

        Region? Bind(OnnxGraph inner, int formals)
        {
            string[] names = [.. inner.Model.Graph.Input.Select(port => port.Name)];
            if (names.Length < formals || names.Length > Region.MaximumInputs ||
                RegionBinding.TryBind(inner, tensorBudget, token, names) is not { } bound ||
                !bound.Inputs.Select(value => value.Name).SequenceEqual(names, StringComparer.Ordinal)) return null;
            for (int i = formals; i < names.Length; ++i)
            {
                if (!graph.TryResolve(names[i], out var capture)) return null;
                ordered.Add(capture);
            }
            return bound.Program;
        }
    }
}
