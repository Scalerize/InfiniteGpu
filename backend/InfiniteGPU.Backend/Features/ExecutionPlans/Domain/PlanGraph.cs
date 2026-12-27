using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Backend.Features.ExecutionPlans.Domain;

internal sealed record PlanVertex(
    Guid Id, int Index, int Level, string Uri, string Digest, long Size, long Peak,
    string[] Inputs, string[] Outputs, int[] Parents, bool Terminal);

internal sealed record CompilerMetadata(OnnxPackageDto? Package, IReadOnlySet<string>? SliceInputNames,
    KernelProfileDto? KernelProfile = null);

internal sealed record PlanContext(Guid PlanId, Guid TaskId, Guid? StageId, int Batch,
    int Batches, ExecutionPlanStatus Status, string Parameters, bool Gpu, bool Npu,
    double Tops, double Mbps, decimal Safety, int Examples, CompilerMetadata Compilation,
    CapturedProgramPlan? Training = null, long Ram = 0, long Disk = 0, string? Result = null, bool TensorParallel = false,
    long VideoReservation = 0)
{
    internal OnnxPackageDto? Package => Compilation.Package;
    internal bool ShouldSlice(string name) =>
        Batches > 1 && (Compilation.SliceInputNames?.Contains(name) ?? true);
}

internal sealed record BatchArtifact(string TensorName, string FileUrl, string Format,
    InferencePayloadType PayloadType, string Sha256);

internal static class PlanGraph
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Arguments(CreateTaskCommand.InferenceParameters? Inference);
    private sealed record CompileSpec(string RunMode, PartitioningOptionsDto? Partitioning, OnnxCompilationDto? Compilation,
        CapturedSgdDto? CapturedSgd, string[]? CompiledInputSlices, KernelProfileDto? KernelProfile)
    {
        // A PC can reconnect under an earlier desktop version after assignment.
        // Recheck the live version even if the requested batch count is unchanged.
        internal int MinimumProtocol =>
            KernelProfile != null || Partitioning?.TensorParallel == true || CapturedSgd != null || Compilation?.Package?.Captured == true
                ? HardwareCapabilitiesDto.CaptureProtocol
                : Compilation != null ? HardwareCapabilitiesDto.TensorProtocol : 0;
    }

    internal static CompilerMetadata Metadata(string compilerSpec)
    {
        var spec = JsonSerializer.Deserialize<CompileSpec>(compilerSpec, Json);
        return new(spec?.Compilation?.Package, spec?.CompiledInputSlices?.ToHashSet(StringComparer.Ordinal),
            spec?.KernelProfile);
    }

    // Store the proven subset on the compiler, never in the requester's parameters.
    // A replacement lease must also clear any selector left by an unstarted plan.
    internal static string? BindSlices(string compilerSpec, IReadOnlyList<string>? slices,
        KernelProfileDto? observed = null)
    {
        const string key = "compiledInputSlices";
        if (slices == null && observed == null && !compilerSpec.Contains(key, StringComparison.Ordinal)) return null;
        var spec = JsonNode.Parse(compilerSpec)!.AsObject();
        bool changed = slices != null || spec.Remove(key);
        if (slices != null) spec[key] = JsonSerializer.SerializeToNode(slices, Json);
        if (observed != null)
        {
            const string runtime = "kernelProfile";
            var declared = spec[runtime]?.Deserialize<KernelProfileDto>(Json);
            var required = KernelProfileDto.Merge(declared, observed);
            if (required != declared)
            {
                spec[runtime] = JsonSerializer.SerializeToNode(required, Json);
                changed = true;
            }
        }
        return changed ? spec.ToJsonString(Json) : null;
    }

    public static CreateTaskCommand.InferenceParameters ReadParameters(string json) =>
        JsonSerializer.Deserialize<Arguments>(json, Json)?.Inference
            ?? throw new InvalidOperationException("The compiler has no input bindings.");

    // Omitted outputs normally mean "return everything". A recurrent program
    // also emits private control scalars that must not become public results.
    internal static bool HasExplicitOutputs(string parameters)
    {
        try { return JsonSerializer.Deserialize<Arguments>(parameters, Json)?.Inference?.Outputs is { Count: > 0 }; }
        catch (JsonException) { return false; }
    }

    internal static bool CanJoin(IReadOnlyList<CreateTaskCommand.InferenceParameters.OutputBinding> outputs) =>
        outputs.Count > 0 && outputs.All(o => o is { PayloadType: InferencePayloadType.Binary } &&
            string.Equals(o.FileFormat, "npy", StringComparison.OrdinalIgnoreCase));

    public static void ValidateContract(ExecutionPlanSubmissionDto plan, string compilerSpec, string parameters,
        int compilerProtocol = 0, int examples = 1, bool requiresAccelerator = false)
    {
        var spec = JsonSerializer.Deserialize<CompileSpec>(compilerSpec, Json);
        if (spec is not { RunMode: "compile", Partitioning: { Enabled: true } options } ||
            compilerProtocol < spec.MinimumProtocol || spec.KernelProfile?.IsValid() == false ||
            plan.SourceKernelProfile is { } source && (spec.CapturedSgd != null ||
                compilerProtocol < HardwareCapabilitiesDto.CaptureProtocol || !source.IsValid()) ||
            requiresAccelerator && (spec.KernelProfile?.CpuOnly == true || plan.SourceKernelProfile is not { CpuOnly: false }) ||
            spec.Compilation is { } limits && (plan.Stages.Count > limits.MaxStages ||
                limits.CanChooseBatches && (long)plan.Stages.Count * plan.MicroBatchCount > limits.MaxStageRuns ||
                plan.Stages.Any(s => s.ModelSizeBytes > limits.MaxStageModelBytes) ||
                limits.Package != null && (plan.Stages.Sum(s => s.ModelSizeBytes) > limits.MaxTransferBytes ||
                    limits.Package.Digest is { } digest &&
                        !digest.Equals(plan.SourceModelSha256, StringComparison.OrdinalIgnoreCase))) ||
            options.TargetStageMemoryBytes > 0 && plan.Stages.Any(s =>
                s.EstimatedPeakMemoryBytes > options.TargetStageMemoryBytes ||
                s.ModelSizeBytes > options.TargetStageMemoryBytes / 2) ||
            spec.CapturedSgd == null && (plan.TrainingSamples.HasValue || plan.TrainingWorkloadSha256 != null) ||
            options.RequestedStageCount > 0 && !options.TensorParallel && spec.CapturedSgd?.TensorParallel != true &&
                options.RequestedStageCount != plan.Stages.Count)
            throw new ArgumentException("Submitted stages do not match the requested partitioning.");

        var inference = ReadParameters(parameters);
        if (options.MicroBatchCount != plan.MicroBatchCount)
        {
            // Only a new desktop request can grant the compiler a non-trivial
            // range. Never reinterpret a user count or an API item's index.
            if (compilerProtocol < HardwareCapabilitiesDto.CaptureProtocol || examples != 1 ||
                spec.CapturedSgd != null || options is not { MicroBatchCount: 1, WarmReplicaCount: 0,
                    TensorParallel: false, RequestedStageCount: 0 } ||
                spec.Compilation is not { CanChooseBatches: true } bounds ||
                plan.MicroBatchCount < 2 || plan.MicroBatchCount > bounds.MaxAutoMicroBatches ||
                bounds.Package != null && plan.Stages.Sum(s => s.ModelSizeBytes) > bounds.MaxTransferBytes / plan.MicroBatchCount ||
                !CanJoin(inference.Outputs))
                throw new ArgumentException("The selected microbatches exceed the compiler's mandate.");
        }
        var original = inference.Bindings.Select(x => x.TensorName).ToHashSet(StringComparer.Ordinal);
        var stages = plan.Stages.OrderBy(s => s.Index).ToArray();
        if (plan.SliceInputNames is { } slices)
        {
            var selected = slices.ToHashSet(StringComparer.Ordinal);
            if (compilerProtocol < HardwareCapabilitiesDto.CaptureProtocol || examples != 1 ||
                plan.MicroBatchCount < 2 || slices.Count != selected.Count ||
                !selected.IsProperSubsetOf(original) || !selected.Overlaps(stages.SelectMany(s => s.InputNames)))
                throw new ArgumentException("Only a subset of the original feeds may be sliced into microbatches.");
        }
        bool repeats = IterationProgram.Validate(stages, original,
            compilerProtocol >= HardwareCapabilitiesDto.CaptureProtocol && spec.CapturedSgd == null &&
            examples == 1 && IterationProgram.Allowed(options));
        if (repeats && (inference.Outputs is not { Count: > 0 } || inference.Outputs.Any(o =>
            o.TensorName == stages[1].OutputNames[^1] || o.TensorName == stages[1].OutputNames[^2])))
            throw new ArgumentException("Recurrent stages require explicit outputs separate from the iteration controls.");
        if (repeats && spec.Compilation is { Package: not null } external &&
            stages.Sum(stage => stage.ModelSizeBytes) > external.MaxTransferBytes / plan.MicroBatchCount)
            throw new ArgumentException("Recurrent stages exceed the package transfer limit.");
        foreach (var stage in stages)
        {
            int program = repeats && stage.Index > 1 ? 1 : stage.Index;
            if (!ArtifactReference.IsFor(stage.ModelBlobUri, plan.TaskId, plan.CompilerSubtaskId,
                    TaskUploadFileType.PlanStage, $"stage-{program}", "onnx"))
                throw new ArgumentException("Stage model must belong to this compiler.");
            ProgramLinks.Check(stages, stage.Index, original, stage.InputNames, stage.PredecessorIndices,
                static parent => parent.OutputNames);
            if (stage.OutputNames.Count == 0 || stage.EstimatedPeakMemoryBytes <= 0 ||
                stage.TopologyLevel != (stage.PredecessorIndices.Count == 0 ? 0 :
                    stage.PredecessorIndices.Max(i => stages[i].TopologyLevel) + 1))
                throw new ArgumentException("Invalid topology level or stage resources.");
            // The final ONNX graph may forward an earlier output, including an unmodified graph input.
            if (stage.IsTerminal && inference.Outputs.Any(o => !stage.OutputNames.Contains(o.TensorName, StringComparer.Ordinal)))
                throw new ArgumentException("The final stage does not provide every requested output.");
        }
        if (options.TensorParallel || spec.CapturedSgd?.TensorParallel == true)
            ProgramLinks.RequireIndependent(stages, options.RequestedStageCount == 0 ? 2 : options.RequestedStageCount,
                static stage => stage.PredecessorIndices);
    }

    internal static string[] Names(string json) => JsonSerializer.Deserialize<string[]>(json, Json) ?? [];
    internal static int[] Parents(string json) => JsonSerializer.Deserialize<int[]>(json, Json) ?? [];
    internal static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
}
