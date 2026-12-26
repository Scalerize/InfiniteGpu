using System.Text.Json;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.ExecutionPlans.Domain;

internal sealed record PlanVertex(
    Guid Id, int Index, int Level, string Uri, string Digest, long Size, long Peak,
    string[] Inputs, string[] Outputs, int[] Parents, bool Terminal);

internal sealed record PlanContext(Guid PlanId, Guid TaskId, Guid? StageId, int Batch,
    int Batches, ExecutionPlanStatus Status, string Parameters, bool Gpu, bool Npu,
    double Tops, double Mbps, decimal Safety, int Examples, OnnxPackageDto? Package);

internal sealed record BatchArtifact(string TensorName, string FileUrl, string Format,
    InferencePayloadType PayloadType, string Sha256);

internal static class PlanGraph
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Arguments(CreateTaskCommand.InferenceParameters? Inference);
    private sealed record CompileSpec(string RunMode, PartitioningOptionsDto? Partitioning, OnnxCompilationDto? Compilation);

    internal static OnnxPackageDto? Package(string compilerSpec) =>
        JsonSerializer.Deserialize<CompileSpec>(compilerSpec, Json)?.Compilation?.Package;

    public static CreateTaskCommand.InferenceParameters ReadParameters(string json) =>
        JsonSerializer.Deserialize<Arguments>(json, Json)?.Inference
            ?? throw new InvalidOperationException("The compiler has no input bindings.");

    public static void ValidateContract(ExecutionPlanSubmissionDto plan, string compilerSpec, string parameters)
    {
        var spec = JsonSerializer.Deserialize<CompileSpec>(compilerSpec, Json);
        if (spec is not { RunMode: "compile", Partitioning: { Enabled: true } options } ||
            options.MicroBatchCount != plan.MicroBatchCount ||
            spec.Compilation is { } limits && (plan.Stages.Count > limits.MaxStages ||
                plan.Stages.Any(s => s.ModelSizeBytes > limits.MaxStageModelBytes) ||
                limits.Package != null && (plan.Stages.Sum(s => s.ModelSizeBytes) > limits.MaxTransferBytes ||
                    limits.Package.Digest is { } digest &&
                        !digest.Equals(plan.SourceModelSha256, StringComparison.OrdinalIgnoreCase))) ||
            options.TargetStageMemoryBytes > 0 && plan.Stages.Any(s =>
                s.EstimatedPeakMemoryBytes > options.TargetStageMemoryBytes ||
                s.ModelSizeBytes > options.TargetStageMemoryBytes / 2) ||
            options.RequestedStageCount > 0 && options.RequestedStageCount != plan.Stages.Count)
            throw new ArgumentException("Submitted stages do not match the requested partitioning.");

        var inference = ReadParameters(parameters);
        var original = inference.Bindings.Select(x => x.TensorName).ToHashSet(StringComparer.Ordinal);
        var stages = plan.Stages.OrderBy(s => s.Index).ToArray();
        foreach (var stage in stages)
        {
            if (!ArtifactReference.IsFor(stage.ModelBlobUri, plan.TaskId, plan.CompilerSubtaskId,
                    TaskUploadFileType.PlanStage, $"stage-{stage.Index}", "onnx"))
                throw new ArgumentException("Stage model must belong to this compiler.");
            if (stage.OutputNames.Count == 0 || stage.EstimatedPeakMemoryBytes <= 0 ||
                stage.TopologyLevel != (stage.PredecessorIndices.Count == 0 ? 0 :
                    stage.PredecessorIndices.Max(i => stages[i].TopologyLevel) + 1))
                throw new ArgumentException("Invalid topology level or stage resources.");
            var required = new HashSet<string>(stage.InputNames, StringComparer.Ordinal);
            foreach (var parent in stage.PredecessorIndices)
            {
                bool consumed = false;
                foreach (var name in stages[parent].OutputNames)
                {
                    if (!stage.InputNames.Contains(name, StringComparer.Ordinal)) continue;
                    if (!required.Remove(name))
                        throw new ArgumentException("Two predecessors supply the same tensor.");
                    consumed = true;
                }
                if (!consumed) throw new ArgumentException("A dependency supplies no input tensor.");
            }
            if (!required.IsSubsetOf(original)) throw new ArgumentException("An input tensor has no source.");
            // The final ONNX graph may forward an earlier output, including an unmodified graph input.
            if (stage.IsTerminal && inference.Outputs.Any(o => !stage.OutputNames.Contains(o.TensorName, StringComparer.Ordinal)))
                throw new ArgumentException("The final stage does not provide every requested output.");
        }
    }

    internal static string[] Names(string json) => JsonSerializer.Deserialize<string[]>(json, Json) ?? [];
    internal static int[] Parents(string json) => JsonSerializer.Deserialize<int[]>(json, Json) ?? [];
    internal static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
}
