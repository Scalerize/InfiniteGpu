namespace InfiniteGPU.Contracts.Models;

/// <summary>Recognize the two supported ORT stateless SGD graphs without depending on an ONNX reader.</summary>
public static class SgdOptimizer
{
    public sealed record Node(string Domain, string OpType, IReadOnlyList<string> Inputs,
        IReadOnlyList<string> Outputs, int AttributeCount);

    public static bool IsStateless(IReadOnlyList<Node> nodes, string outputName, int outputElementType)
    {
        const int boolean = 9;
        if (outputElementType != boolean || string.IsNullOrWhiteSpace(outputName) ||
            nodes is not { Count: 1 or 2 } ||
            nodes[0] is not { Domain: "com.microsoft", OpType: "SGDOptimizerV2", Inputs.Count: 3,
                Outputs: [var flag], AttributeCount: 0 } step ||
            string.IsNullOrWhiteSpace(flag) || step.Inputs.Any(string.IsNullOrWhiteSpace) ||
            step.Inputs.Distinct(StringComparer.Ordinal).Count() != 3 ||
            step.Inputs.Contains(flag, StringComparer.Ordinal) || step.Inputs.Contains(outputName, StringComparer.Ordinal))
            return false;

        // ORT 1.19 advertises a scalar but its CPU kernel emits a single-element vector.
        // Squeeze is allowed on the completion flag only, never on a parameter or gradient.
        return nodes.Count == 1 ? flag == outputName :
            flag != outputName && nodes[1] is { Domain: "", OpType: "Squeeze", AttributeCount: 0,
                Inputs: [var input], Outputs: [var output] } && input == flag && output == outputName;
    }
}
