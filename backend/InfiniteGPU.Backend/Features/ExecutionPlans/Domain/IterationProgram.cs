using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.ExecutionPlans.Domain;

/// <summary>
/// Stage zero supplies the initial states. Successive leases execute the exact
/// program of stage one, each consuming only the preceding version of those
/// states. The server maps logical state names back to the program's input ports.
/// </summary>
internal static class IterationProgram
{
    internal const string Marker = "\"iterationReuse\":true";

    internal static bool Allowed(PartitioningOptionsDto? options) =>
        options is { Enabled: true, RequestedStageCount: >= 3, WarmReplicaCount: 0, TensorParallel: false };

    internal static bool Validate(ExecutionStageSubmissionDto[] stages, IReadOnlySet<string> original,
        bool permitted)
    {
        if (stages.Length < 3 || stages[1].ModelBlobUri != stages[2].ModelBlobUri) return false;
        var seed = stages[0];
        var first = stages[1];
        int state = first.OutputNames.Count;
        if (!permitted || state < 3 || first.InputNames.Count < state || first.IsTerminal ||
            first.PredecessorIndices is not [0] || first.OutputNames.Any(original.Contains) ||
            first.OutputNames.Intersect(seed.OutputNames, StringComparer.Ordinal).Any() ||
            first.InputNames.Take(state).Except(seed.OutputNames, StringComparer.Ordinal).Any())
            throw Invalid();

        var invariants = first.InputNames.Skip(state).ToArray();
        bool keepSeed = invariants.Intersect(seed.OutputNames, StringComparer.Ordinal).Any();
        for (int rank = 2; rank < stages.Length; ++rank)
        {
            var next = stages[rank];
            if (next.ModelBlobUri != first.ModelBlobUri || next.ModelSha256 != first.ModelSha256 ||
                next.Work != first.Work ||
                next.ModelSizeBytes != first.ModelSizeBytes || next.EstimatedPeakMemoryBytes != first.EstimatedPeakMemoryBytes ||
                !next.OutputNames.SequenceEqual(first.OutputNames, StringComparer.Ordinal) ||
                !next.InputNames.SequenceEqual(first.OutputNames.Concat(invariants), StringComparer.Ordinal) ||
                next.PredecessorIndices.Count != (keepSeed ? 2 : 1) ||
                next.PredecessorIndices[^1] != rank - 1 || keepSeed && next.PredecessorIndices[0] != 0)
                throw Invalid();
        }

        return true;

        static ArgumentException Invalid() =>
            new("A recurrent stage must consume the previous states with the authorized program and immutable inputs.");
    }

    internal static bool Repeats(IReadOnlyList<ExecutionStageSubmissionDto> stages) =>
        stages.Count >= 3 && stages.First(s => s.Index == 1).ModelBlobUri == stages.First(s => s.Index == 2).ModelBlobUri;

    internal static bool Repeats(PlanVertex[] stages) =>
        stages.Length >= 3 && stages[1].Uri == stages[2].Uri;
}
