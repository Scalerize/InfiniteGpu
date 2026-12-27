namespace InfiniteGPU.Compute.Models;

public sealed partial record TensorProgram
{
    internal const string SequenceLabel = "text-classification";
    internal const string TokenLabel = "token-classification";
    internal const string Hypothesis = "zero-shot-classification";

    // Previous releases exposed every label head as three operations. A saved
    // request can be replayed if the matrices still implement its exact shape.
    // These are never advertised or accepted as new model selections.
    internal string[] ReplayOnly { get; init; } = [];
    internal bool AmbiguousClassifier { get; init; }
    // Some new readers improve the interpretation of an existing operation.
    // Others enable a shape that no V1 worker could load. Only the former
    // have an executable V1 interpretation for a previously assigned lease.
    internal readonly record struct ComponentTask(string Name, bool CanReplayV1 = false);
    internal ComponentTask[] ComponentTasks { get; init; } = [];
    internal int MaskRows { get; init; }

    internal TensorProgram WithDeclaredTask(string? tag)
    {
        if (!AmbiguousClassifier) return this;
        string? selected = tag switch
        {
            SequenceLabel or "sentiment-analysis" => SequenceLabel,
            TokenLabel or "ner" => TokenLabel,
            _ => null
        };
        if (selected == null || !Supports(selected)) return this;
        string incompatible = selected == SequenceLabel ? TokenLabel : SequenceLabel;
        return this with
        {
            Tasks = [selected, .. Tasks.Where(t => t != incompatible && t != selected)],
            ReplayOnly = [.. ReplayOnly, incompatible],
            AmbiguousClassifier = false
        };
    }
}
