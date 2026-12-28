using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Lower operations with provider-specific numerical differences on a copy of the validated graph.</summary>
internal static class AcceleratorGraph
{
    internal static bool RequiresAdaptation(Operation step) =>
        NeedsExpansion(step) || IsCrop(step) || IsVector(step) || IsBooleanCast(step) || PrecisionFix(step) != null;

    internal static bool SameExpansion(Operation step) =>
        step.Semantics is RecurrentLayer ? NeedsExpansion(step) : !RequiresAdaptation(step);

    private static bool NeedsExpansion(Operation step, bool recurrentOnly = false) =>
        step.Operator is { Domain: "", Name: "RNN" or "GRU" or "LSTM" } &&
        (recurrentOnly || step.Outputs.Length != 1 || step.Semantics is not RecurrentLayer op || !RecurrentPlan.NativeSequence(op));

    internal static bool CanAdapt(OnnxGraph graph, bool recurrentOnly = false)
    {
        int remaining = Math.Min(RecurrentPlan.NodeBudget, OnnxEnvelope.MaxNodes - graph.Nodes.Length);
        foreach (var step in graph.Nodes)
        {
            if (recurrentOnly && step.Semantics is not RecurrentLayer) continue;
            if (UnsupportedAdaptation(step, recurrentOnly)) return false;
            if (!NeedsExpansion(step, recurrentOnly)) continue;
            var op = (RecurrentLayer)step.Semantics!;
            long frames = step.Inputs[0].Layout.Dimensions[op.BatchFirst ? 1 : 0];
            if (!RecurrentPlan.Reserve(op, frames, ref remaining)) return false;
        }
        return true;
    }

    private static bool IsCrop(Operation step) =>
        step.Semantics is TensorPadding padding && (padding.Crops || step.Operator.Name == "CenterCropPad");

    private static bool UnsupportedAdaptation(Operation step, bool recurrentOnly = false) =>
        NeedsExpansion(step, recurrentOnly) && (step.Operator.Version < 11 || step.Semantics is not RecurrentLayer ||
            step.Inputs.Length == 0 || step.Inputs[0].Layout.HasVariableSize ||
            step.Inputs[0].Layout.Dimensions.Length != 3 ||
            step.Inputs[0].Layout.ElementType != (int)ScalarType.Float32) ||
        !recurrentOnly && IsCrop(step) && (step.Inputs.Length == 0 || step.Inputs[0].Layout.HasVariableSize ||
            step.Inputs[0].Layout.ElementType != (int)ScalarType.Float32) ||
        !recurrentOnly && step.Operator is { Domain: "", Name: "Pad" } && step.Semantics is not TensorPadding &&
            (step.Inputs.Length < 2 || step.Inputs[1].Layout.Integers is not { } extents || extents.Any(n => n < 0)) ||
        IsBooleanCast(step) && (step.Operator.Version < 11 ||
            (ScalarType)step.Inputs[0].Layout.ElementType is not (ScalarType.Float32 or ScalarType.Int64)) ||
        PrecisionFix(step) != null && (step.Operator.Version < 9 || step.Inputs.Length != 1 ||
            (ScalarType)step.Inputs[0].Layout.ElementType != ScalarType.Float32);

    private static OperationKind? PrecisionFix(Operation step) => step.Operator switch
    {
        { Domain: "", Name: "Asin" } => OperationKind.Asin,
        { Domain: "", Name: "Atan" } => OperationKind.Atan,
        { Domain: "", Name: "Asinh" } => OperationKind.Asinh,
        _ => null
    };

    private static bool IsBooleanCast(Operation step) =>
        step.Operator is { Domain: "", Name: "Cast" or "CastLike" } && step.Inputs.Length > 0 &&
        step.Inputs[0].Layout.ElementType != (int)ScalarType.Bool &&
        step.Outputs is [var output] && output.Layout.ElementType == (int)ScalarType.Bool;

    private static bool IsVector(Operation step) =>
        step.Operator is { Domain: "", Name: "MatMul" } &&
        step.Inputs is [var left, var right] &&
        (left.Layout.Dimensions.Length == 1 || right.Layout.Dimensions.Length == 1);

    internal static ModelProto Adapt(OnnxGraph graph, CancellationToken token, bool recurrentOnly = false)
    {
        var source = graph.Model.Graph;
        var names = new GraphNames(source, token);
        foreach (var node in source.Node)
            if (node.Name.Length != 0) names.TryReserve(node.Name);
        var result = graph.CreateHeader();
        var body = result.Graph = new GraphProto
        {
            Name = source.Name, DocString = source.DocString,
            Input = { source.Input }, Output = { source.Output }, ValueInfo = { source.ValueInfo },
            Initializer = { source.Initializer }, SparseInitializer = { source.SparseInitializer }
        };
        // The analyzed order is topological even when the source order isn't.
        foreach (var step in graph.Nodes)
        {
            token.ThrowIfCancellationRequested();
            var node = source.Node[step.SourceIndex];
            if (recurrentOnly && step.Semantics is not RecurrentLayer)
            {
                body.Node.Add(node);
                continue;
            }
            if (NeedsExpansion(step, recurrentOnly))
            {
                if (UnsupportedAdaptation(step, recurrentOnly)) throw OnnxFields.Malformed();
                var op = (RecurrentLayer)step.Semantics!;
                var dimensions = step.Inputs[0].Layout.Dimensions;
                var nodes = new List<NodeProto>();
                var expr = new OnnxExpression(node.Domain, names, nodes);
                var expanded = new RecurrentComposition(expr, op, dimensions[op.BatchFirst ? 0 : 1],
                    dimensions[op.BatchFirst ? 1 : 0]);
                expanded.Emit(node, op.BatchFirst, token);
                body.Node.AddRange(nodes);
                continue;
            }
            if (IsCrop(step))
            {
                if (UnsupportedAdaptation(step)) throw OnnxFields.Malformed();
                RegionModel.LowerCropping(body, node, (TensorPadding)step.Semantics!,
                    step.Inputs[0].Layout.Dimensions, step.Operator.Version, names);
                continue;
            }
            if (IsVector(step))
            {
                if (node.Input.Count != 2 || node.Output.Count != 1 || node.Attribute.Count != 0)
                    throw OnnxFields.Malformed();
                node = node.Clone();
                RegionModel.LowerVectorProduct(body, node, step.Inputs[0].Layout.Dimensions.Length,
                    step.Inputs[1].Layout.Dimensions.Length, step.Operator.Version, names.NewNode, names.Fresh);
            }
            else if (IsBooleanCast(step))
            {
                if (UnsupportedAdaptation(step) || node.Input.Count != (node.OpType == "Cast" ? 1 : 2) ||
                    node.Output.Count != 1) throw OnnxFields.Malformed();
                node = node.Clone();
                RegionModel.LowerBooleanCast(body, node, (ScalarType)step.Inputs[0].Layout.ElementType,
                    names.NewNode, names.Fresh);
            }
            else if (PrecisionFix(step) is { } kind)
            {
                if (UnsupportedAdaptation(step) || node.Input.Count != 1 ||
                    node.Output.Count != 1 || node.Attribute.Count != 0) throw OnnxFields.Malformed();
                node = node.Clone();
                PointwiseModel.Lower(body, node, new TensorOperation(kind), names.NewNode, names.Fresh);
            }
            body.Node.Add(node);
        }
        return result;
    }
}
