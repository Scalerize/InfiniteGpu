using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Operator admission shared by the graph importer and the execution boundary.</summary>
internal static class OperatorAdmission
{
    internal static void CheckOperator(NodeProto node, long microsoftOpset = 0)
    {
        if (node.Output.Count == 0 || node.OpType is { Length: 0 or > 128 }) throw Unsupported();
        foreach (var c in node.OpType)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') throw Unsupported();
        if (node.Domain is "" or "ai.onnx")
        {
            if (node.OpType is "Loop" or "Scan" && !BoundedIteration.HasBody(node)) throw Unsupported();
            if (node.OpType is "IfThenElse" or "Optional" or "StringConcat" or
                "StringNormalizer" or "StringSplit" or "RegexFullMatch" or "ConcatFromSequence" or
                "SplitToSequence" || node.OpType.StartsWith("Sequence", StringComparison.Ordinal))
                throw Unsupported();
            return;
        }
        // Only enumerated numeric kernels, never an extension, opaque invocation or external I/O.
        if (node.Domain == "ai.onnx.ml" && ShapeInference.EstimatorNames.Contains(node.OpType)) return;
        if (PortableOptimizers.Supports(node.OpType, node.Domain) || GradientScope.Supports(node.OpType, node.Domain)) return;
        if (node.Domain == GraphRequirements.MicrosoftDomain && microsoftOpset == GraphRequirements.MicrosoftOpset &&
            GraphRequirements.MicrosoftFeatures(node.OpType) != 0)
            return;
        throw Unsupported();
    }

    internal static NotSupportedException Unsupported() => new("This operator or declaration is unsupported on shared inference workers.");
}
