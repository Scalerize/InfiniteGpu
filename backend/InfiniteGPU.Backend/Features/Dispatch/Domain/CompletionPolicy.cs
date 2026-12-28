using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Training.Domain;
using InfiniteGPU.Runtime;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Backend.Features.Dispatch.Domain;

public readonly record struct WorkerLease(
    Guid SubtaskId, Guid LeaseId, Guid DeviceId, string ProviderId, string? ConnectionId = null)
{
    internal bool IsValid => SubtaskId != Guid.Empty && LeaseId != Guid.Empty && DeviceId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(ProviderId) && ConnectionId != "";
}

internal sealed record LeaseSnapshot(
    Guid TaskId, string RequestorId, TaskType Type, bool Api, DateTime Acquired, DateTime? Released,
    DateTime Expiry, string? ProviderType, long Ram, bool Gpu, bool Npu, int ShardCount, int ShardIndex,
    Guid? StageId, string Spec, string Parameters, SubtaskStatus Status, byte[] Version, int Attempts,
    string? PreviousResult, bool Cooperative, Guid? GroupId, bool RequiresGpu, bool RequiresNpu, WorkerLease Lease,
    bool Metered, long VideoBytes, long StageSize, long ReservedRamBytes, long ReservedVideoBytes,
    bool Pipeline = false, bool Intermediate = false, Guid? PendingActivationId = null, string? ActivationOfferJson = null, bool Mixed = false)
{
    internal int ProtocolVersion { get; init; }
    internal bool AutomaticClient { get; init; }
    internal bool PinnedProcessor { get; init; }
    internal bool AutomaticGpu { get; init; }
    internal bool AutomaticNpu { get; init; }
    internal DateTime? RegionExpiresAtUtc { get; init; }
    internal long? RegionMaxOutputBytes { get; init; }
    internal PhaseLease? TrainingRegion { get; init; }
    public bool Active(DateTime now) => Released is null && Expiry > now &&
        (RegionExpiresAtUtc == null || RegionExpiresAtUtc > now) &&
        Status is SubtaskStatus.Executing or SubtaskStatus.Assigned;
}

internal sealed record AcceptedResult(string Json, double Seconds, decimal ProviderAmount, bool Compiler,
    string? MeterJson = null, decimal? Charge = null)
{
    internal string? RegionSpec { get; init; }
    public decimal RequesterAmount => Charge ?? ProviderAmount * 1.2m;
}

/// <summary>Checks reported work against the acquired lease. No amounts supplied by a worker are trusted.</summary>
internal static class CompletionPolicy
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool TrySerialize(SubmitResultDto result, WorkerLease lease, int limit, out string json,
        out ProviderArtifact[] files)
    {
        json = string.Empty;
        files = [];
        if (!lease.IsValid || result.SubtaskId != lease.SubtaskId || result.LeaseId != lease.LeaseId ||
            result.Metrics is null || result.Outputs is null) return false;
        try
        {
            // The private lease capability is deliberately absent from the requester's result.
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                result.SubtaskId, result.CompletedAtUtc, result.Metrics, result.Outputs
            }, Json);
            if (bytes.Length > limit) return false;
            using var document = JsonDocument.Parse(bytes);
            var outputs = document.RootElement.GetProperty("outputs");
            if (outputs.ValueKind != JsonValueKind.Array) return false;
            List<ProviderArtifact>? artifacts = null;
            foreach (var output in outputs.EnumerateArray())
            {
                if (Field(output, "fileUrl") is not { Length: > 0 } reference) continue;
                if (!ArtifactReference.TryParse(reference, out var address) || address.SubtaskId != lease.SubtaskId ||
                    address.FileType is not (TaskUploadFileType.Output or TaskUploadFileType.CheckpointShard))
                    return false;
                // Older ONNX and pipeline clients do not include a byte count.
                long? expected = null;
                if (output.TryGetProperty("training", out var training) && training.ValueKind == JsonValueKind.Object &&
                    training.TryGetProperty("checkpointBytes", out var length))
                {
                    if (length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out var size) || size <= 0)
                        return false;
                    expected = size;
                }
                if (output.TryGetProperty("bytes", out var artifactSize) && artifactSize.ValueKind != JsonValueKind.Null)
                {
                    if (artifactSize.ValueKind != JsonValueKind.Number || !artifactSize.TryGetInt64(out long n) || n < 1 ||
                        expected.HasValue && expected.Value != n) return false;
                    expected = n;
                }
                (artifacts ??= []).Add(new ProviderArtifact(address, expected));
            }
            files = artifacts?.ToArray() ?? [];
            json = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    // Called only for a validated all-file region. Legacy ONNX workers omit the optional
    // length. A supplied length must match the immutable blob as well as the total ceiling.
    internal static bool BindRegionSizes(string json, ProviderArtifact[] files)
    {
        using var document = JsonDocument.Parse(json);
        var outputs = document.RootElement.GetProperty("outputs");
        if (outputs.GetArrayLength() != files.Length) return false;
        var index = 0;
        foreach (var output in outputs.EnumerateArray())
        {
            if (output.TryGetProperty("bytes", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long size) || size <= 0) return false;
                files[index] = files[index] with { ExpectedBytes = size };
            }
            index++;
        }
        return true;
    }

    private static bool ValidCounters(LeaseSnapshot work, ExecutionMetricsDto metrics, DateTime now)
    {
        if (!work.Active(now) || work.Ram <= 0 ||
            !double.IsFinite(metrics.DurationSeconds) || metrics.DurationSeconds < 0 ||
            metrics.DurationSeconds > (now - work.Acquired).TotalSeconds ||
            !double.IsFinite(metrics.MemoryGBytes) || metrics.MemoryGBytes < 0 ||
            metrics.MemoryGBytes > work.Ram / 1_073_741_824d + 0.000001d)
            return false;
        return true;
    }

    internal static AcceptedResult? GuidanceReceipt(LeaseSnapshot work, GuidanceReceiptDto proof, DateTime now)
    {
        if (!work.Metered || !work.Pipeline || work.Cooperative || !work.Intermediate ||
            work.StageId == null || work.GroupId == null || work.PendingActivationId != proof.SourceId ||
            proof.LeaseId != work.Lease.LeaseId || proof.SubtaskId != work.Lease.SubtaskId || proof.Receipt == Guid.Empty ||
            proof.Metrics is not { Device: "cpu", InputUnits: 0, OutputUnits: 0, AcceleratorBytes: 0 } metrics ||
            !ValidCounters(work, metrics, now)) return null;
        var parameters = JsonSerializer.Deserialize<PipelineParameters>(work.Parameters, Json);
        if (parameters?.GuidanceSeat is not { Negative: true } seat || seat.Scope != GuidanceSeat.Session(proof.Receipt) ||
            parameters.Inputs.Count != 0 || parameters.Partition is not { Input: null, Join: null } partition ||
            (uint)partition.Index >= (uint)partition.Stages.Length || partition.Stages[partition.Index].Guidance == null)
            return null;
        long ram = work.ReservedRamBytes > 0 ? Math.Min(work.Ram, work.ReservedRamBytes) : work.Ram;
        var meter = Meter.Capture(metrics, "cpu", ram, 0, false, "pipeline-stage", Math.Max(1L, work.StageSize) / 2m);
        if (meter.ActiveSeconds <= 0 || meter.RamBytes <= 0) return null;
        return new AcceptedResult("""{"outputs":[]}""", metrics.DurationSeconds, 0, false, JsonSerializer.Serialize(meter));
    }

    public static AcceptedResult? Validate(
        LeaseSnapshot work, Guid subtaskId, ExecutionMetricsDto metrics, string json, DateTime now,
        bool phaseOutputsVerified = false)
    {
        if (work.PendingActivationId.HasValue || !ValidCounters(work, metrics, now)) return null;

        try
        {
            using var spec = JsonDocument.Parse(work.Spec);
            var mode = Field(spec.RootElement, "runMode");
            var logicalPhase = Field(spec.RootElement, "regionPhase");
            if (metrics.RegionPhase != logicalPhase || (work.TrainingRegion != null) != (logicalPhase != null) ||
                logicalPhase != null &&
                (logicalPhase is not ("forward" or "backward") || mode != "inference" ||
                 work.TrainingRegion?.Allows(work, logicalPhase, metrics, Field(spec.RootElement, "portableProfile")) != true))
                return null;
            if (work.Cooperative != (mode == "language-stage")) return null;
            var compiler = mode == "compile";
            // Capture normalizes counters by engine. Reject incompatible source measurements
            // before a CPU preparation report could lose accelerator or token fields.
            if (compiler && (metrics.AcceleratorBytes != 0 || metrics.SharedMemory ||
                metrics.InputUnits != 0 || metrics.OutputUnits != 0)) return null;
            var reported = metrics.Device?.Trim().ToLowerInvariant();
            var registered = work.ProviderType?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(reported)) return null;
            if (work.PinnedProcessor && (work.AutomaticGpu == work.AutomaticNpu ||
                reported != (work.AutomaticGpu ? "gpu" : "npu"))) return null;
            if (!work.RequiresGpu && !work.RequiresNpu && work.ReservedVideoBytes == 0 &&
                (work.AutomaticClient || work.AutomaticGpu || work.AutomaticNpu) &&
                (reported == "gpu" && (!work.AutomaticGpu || metrics.AcceleratorBytes < 0 ||
                    metrics.AcceleratorBytes > Math.Min(work.VideoBytes, work.ReservedRamBytes)) ||
                 reported == "npu" && !work.AutomaticNpu)) return null;

            // Both the compiler and the parameter reducer use the CPU regardless of the ONNX inference backend.
            var device = (mode, reported) switch
            {
                ("compile", "compiler-cpu" or "cpu") => "cpu",
                ("training-aggregate", "local-sgd-aggregator" or "cpu") => "cpu",
                ("compile" or "training-aggregate", _) => null,
                ("language-stage" or "training" or "training-stage" or "training-step", "cpu") => "cpu",
                ("language-stage" or "training" or "training-stage" or "training-step", _) => null,
                (_, "cpu") when !work.RequiresGpu && !work.RequiresNpu => "cpu",
                (_, "gpu") when !work.RequiresNpu && registered == "gpu" && work.Gpu => "gpu",
                (_, "npu") when !work.RequiresGpu && work.Npu &&
                    (registered == "npu" || registered == "gpu" && (work.RequiresNpu || work.AutomaticNpu)) => "npu",
                _ => null
            };
            if (device is null) return null;
            if (work.Type == TaskType.Train &&
                (device != "cpu" || metrics.SharedMemory || metrics.AcceleratorBytes < 0 ||
                 !work.Cooperative && metrics.AcceleratorBytes != 0 ||
                 !TrainingBilling.AllowsStep(Processor.Cpu, work.Cooperative ? "language" : "onnx")))
                return null;
            // A portable assignment has no dedicated VRAM. A completed run must match
            // the accelerator permission on this lease and the bounded tensor arena.
            bool portable = work.RegionExpiresAtUtc != null &&
                Field(spec.RootElement, "portableProfile") == WorkerEngineProfileDto.PortableRegionProfile;
            if (portable &&
                (device == "cpu" ? metrics.AcceleratorBytes != 0 :
                    !metrics.SharedMemory || metrics.AcceleratorBytes is <= 0 or > WorkerEngineProfileDto.PortableTensorBytes ||
                    device == "gpu" && !work.AutomaticGpu || device == "npu" && !work.AutomaticNpu))
                return null;
            if (spec.RootElement.TryGetProperty("kernelProfile", out var profile) &&
                profile.ValueKind == JsonValueKind.Object && profile.TryGetProperty("cpuOnly", out var cpuOnly) &&
                cpuOnly.ValueKind == JsonValueKind.True && (device != "cpu" ||
                    KernelProfileDto.ReservesAccelerator(work.RequiresGpu, work.RequiresNpu, work.ReservedVideoBytes)))
                return null;
            using var result = JsonDocument.Parse(json);
            var outputs = result.RootElement.GetProperty("outputs");
            if (work.ActivationOfferJson is { } offered && ActivationOffer.Read(offered).Result.Json != json)
                return null;
            if (work.Cooperative && work.Intermediate && work.ShardIndex == 0)
            {
                if (!ValidCodes(work, subtaskId, spec.RootElement, outputs)) return null;
            }
            else if (!ValidOutputs(work, subtaskId, mode, spec.RootElement, outputs)) return null;
            if (work.Metered)
            {
                decimal effort = 1;
                if (mode == "pipeline")
                {
                    if (device != "cpu" || !ValidPipeline(work, metrics, result.RootElement.GetProperty("outputs")))
                        return null;
                    if (work.StageId.HasValue)
                    {
                        mode = "pipeline-stage";
                        effort = Math.Max(1L, work.StageSize);
                    }
                }
                else if (work.Cooperative)
                {
                    if (!spec.RootElement.TryGetProperty("language", out var stage) ||
                        !stage.TryGetProperty("layerCount", out var count) || !count.TryGetInt32(out var layers) || layers < 1)
                        return null;
                    effort = layers;
                    if (spec.RootElement.TryGetProperty("tensorEffort", out var share))
                    {
                        if (!share.TryGetDecimal(out effort) || effort <= 0 || effort > layers) return null;
                    }
                    if (work.StageId.HasValue)
                    {
                        if (!spec.RootElement.TryGetProperty("mediaEffort", out var value) ||
                            !value.TryGetInt64(out long bytes) || bytes <= 0) return null;
                        effort = bytes;
                    }
                }
                else if (work.StageId.HasValue) effort = Math.Max(1, work.StageSize);
                else if (mode == "training" && (work.GroupId.HasValue ||
                    spec.RootElement.TryGetProperty("trainingRound", out var round) && round.ValueKind == JsonValueKind.Object))
                {
                    // A quoted single-PC run also carries a round to validate its dataset and optimizer counts.
                    // A final synchronous batch can have just one worker and still belongs to the group.
                    if (TrainingExecutionSpec.WorkerEffort(spec.RootElement, result.RootElement.GetProperty("outputs"),
                            work.ShardIndex, work.ShardCount) is not { } weight)
                        return null;
                    effort = weight;
                }
                var ram = work.ReservedRamBytes > 0 ? Math.Min(work.Ram, work.ReservedRamBytes) : work.Ram;
                var video = work.ReservedVideoBytes > 0 ? Math.Min(work.VideoBytes, work.ReservedVideoBytes) : work.VideoBytes;
                if (logicalPhase != null && device == "npu") video = ram;
                if (work.AutomaticGpu) video = Math.Min(video, work.ReservedRamBytes);
                var meter = Meter.Capture(metrics, device, ram, video, work.Cooperative,
                    mode ?? "inference", effort);
                // Preserve the validated profile before the lease state is cleared on completion.
                // Never infer permission from the device name or a provider-supplied result field.
                if (portable && !work.RequiresGpu && !work.RequiresNpu && work.ReservedVideoBytes == 0)
                    meter = meter with
                    {
                        PortableProfile = WorkerEngineProfileDto.PortableRegionProfile,
                        Shared = metrics.SharedMemory
                    };
                if (logicalPhase != null)
                {
                    if (meter.ActiveSeconds <= 0 || meter.RamBytes <= 0 || meter.VideoBytes != metrics.AcceleratorBytes)
                        return null;
                    meter = meter with { RegionPhase = logicalPhase, VerifiedRegionOutputs = phaseOutputsVerified };
                }
                return new AcceptedResult(json, metrics.DurationSeconds, 0, compiler, JsonSerializer.Serialize(meter));
            }
            var price = CalculateCost(TimeSpan.FromSeconds(metrics.DurationSeconds), device, (long)metrics.MemoryGBytes);
            return new AcceptedResult(json, metrics.DurationSeconds, price, compiler);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ValidOutputs(LeaseSnapshot work, Guid subtaskId, string? mode, JsonElement spec, JsonElement outputs)
    {
        if (outputs.ValueKind != JsonValueKind.Array) return false;
        if (mode == "compile") return outputs.GetArrayLength() == 0;
        if (outputs.GetArrayLength() == 0) return false;
        if (mode == "training-step")
        {
            if (work.Type != TaskType.Train || work.StageId == null || work.GroupId == null ||
                !spec.TryGetProperty("trainingRound", out var current) ||
                !spec.TryGetProperty("capturedSgd", out var captured) ||
                current.Deserialize<TrainingRoundDto>(Json) is not { } round ||
                captured.Deserialize<CapturedSgdDto>(Json) is not { } program) return false;
            try
            {
                var result = new TrainingResult(outputs.Deserialize<CheckpointArtifact[]>(Json));
                CapturedProgramPlan.VerifiedUpdate(work.TaskId, subtaskId, round, program, result);
                return true;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException)
            {
                return false;
            }
        }
        bool backward = mode == "training-stage";
        if (backward && (work.Type != TaskType.Train || !work.StageId.HasValue || !work.GroupId.HasValue))
            return false;
        bool contribution = backward && spec.TryGetProperty("sgdBatch", out var group) &&
            group.ValueKind == JsonValueKind.Object;
        if (contribution && (outputs.GetArrayLength() != 1 || work.ShardIndex < 0 ||
            work.ShardIndex >= work.ShardCount - 1)) return false;
        bool training = work.Type == TaskType.Train && !backward;

        var seen = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var output in outputs.EnumerateArray())
        {
            var name = Field(output, "tensorName");
            if (string.IsNullOrWhiteSpace(name) || !seen.TryAdd(name, output)) return false;
            var file = Field(output, "fileUrl");
            if (work.RegionMaxOutputBytes.HasValue && (string.IsNullOrEmpty(file) || !PlanGraph.IsDigest(Field(output, "sha256")) ||
                Field(output, "payloadType") != "Binary" || (Field(output, "format") ?? Field(output, "fileFormat")) != "npy" ||
                output.TryGetProperty("payload", out var inline) && inline.ValueKind != JsonValueKind.Null)) return false;
            if (backward && (!PlanGraph.IsDigest(Field(output, "sha256")) ||
                Field(output, "format") != "igt" || Field(output, "payloadType") != "Binary" ||
                string.IsNullOrEmpty(file) || contribution && name != SgdMicroBatchDto.Output)) return false;
            if (work.Cooperative)
            {
                if (!ValidLanguageOutput(work, subtaskId, output, name, file)) return false;
                continue;
            }
            if (string.IsNullOrEmpty(file))
            {
                if (training && name == "updated_weights" ||
                    !output.TryGetProperty("payload", out var value) ||
                    value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                    Field(output, "payloadType")?.Equals("Binary", StringComparison.OrdinalIgnoreCase) == true)
                    return false;
                continue;
            }

            var format = Field(output, "format") ?? Field(output, "fileFormat");
            if (string.IsNullOrWhiteSpace(format) || format.Length > 50) return false;
            if (training && name == "updated_weights")
            {
                var checkpoint = work.ShardIndex < 0 ? "aggregate" : $"worker-{work.ShardIndex}";
                var matchingCheckpoint = format == "ckpt" && ArtifactReference.IsFor(file, work.TaskId, subtaskId,
                    TaskUploadFileType.CheckpointShard, checkpoint, "ckpt");
                if (!matchingCheckpoint && (work.ShardCount > 1 || !ArtifactReference.IsFor(
                        file, work.TaskId, subtaskId, TaskUploadFileType.Output, name, format))) return false;
            }
            else if (!ArtifactReference.IsFor(file, work.TaskId, subtaskId, TaskUploadFileType.Output, name, format))
                return false;
        }
        if (work.Cooperative)
        {
            if (!seen.ContainsKey("stage")) return false;
            if (work.Type != TaskType.Train)
                return work.ShardIndex != 0 || (seen.ContainsKey("text") ^ seen.ContainsKey("texts"));
            // Layer stages own disjoint files. A tensor group reduces its gradients
            // before committing the full adapter on rank zero. Trust only the lease.
            bool owner = work.ShardIndex == 0 || !spec.TryGetProperty("tensorEffort", out _);
            return seen.ContainsKey("adapter") == owner;
        }
        if (training) return seen.ContainsKey("updated_weights");
        using var parameters = JsonDocument.Parse(work.Parameters);
        if (parameters.RootElement.ValueKind == JsonValueKind.Object &&
            parameters.RootElement.TryGetProperty("inference", out var inference) &&
            inference.ValueKind == JsonValueKind.Object &&
            inference.TryGetProperty("outputs", out var bindings) && bindings.ValueKind == JsonValueKind.Array)
        {
            if ((backward || work.RegionMaxOutputBytes.HasValue) && bindings.GetArrayLength() != seen.Count) return false;
            foreach (var expected in bindings.EnumerateArray())
            {
                if (Field(expected, "tensorName") is not { } expectedName || !seen.TryGetValue(expectedName, out var output))
                    return false;
                if (RequiresBinary(expected) && !MatchesBinary(expected, output)) return false;
            }
        }
        else if (work.RegionMaxOutputBytes.HasValue) return false;
        return true;
    }

    private static bool RequiresBinary(JsonElement expected) =>
        string.Equals(Field(expected, "payloadType"), nameof(InferencePayloadType.Binary), StringComparison.OrdinalIgnoreCase) ||
        expected.TryGetProperty("payloadType", out var type) && type.ValueKind == JsonValueKind.Number &&
        type.TryGetInt32(out var value) && value == (int)InferencePayloadType.Binary;

    private static bool MatchesBinary(JsonElement expected, JsonElement output)
    {
        // The ONNX worker defaults to NumPy and emits both aliases. Earlier clients emitted just one.
        var format = (Field(expected, "fileFormat") ?? Field(expected, "format"))?.TrimStart('.');
        if (string.IsNullOrWhiteSpace(format)) format = "npy";
        return Field(output, "fileUrl") is { Length: > 0 } &&
            string.Equals(Field(output, "payloadType"), nameof(InferencePayloadType.Binary), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Field(output, "format") ?? Field(output, "fileFormat"), format, StringComparison.OrdinalIgnoreCase) &&
            (Field(output, "fileFormat") is not { } alias || alias.Equals(format, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ValidPipeline(LeaseSnapshot work, ExecutionMetricsDto metrics, JsonElement outputs)
    {
        var parameters = JsonSerializer.Deserialize<PipelineParameters>(work.Parameters, Json);
        if (parameters is null) return false;
        int total = outputs.GetArrayLength();
        if (total != parameters.Pipeline.Outputs.Length && parameters.Partition is not { Index: 0, MaxWindows: > 1 })
            return false;
        if (parameters.Partition is { } partition)
        {
            if (!work.Pipeline || work.StageId == null || work.GroupId == null ||
                (uint)partition.Index >= (uint)partition.Stages.Length) return false;
            var guidance = partition.Stages[partition.Index].Guidance;
            if (guidance is { Required: true } && parameters.GuidanceSeat == null ||
                parameters.GuidanceSeat is { Negative: true } ||
                parameters.GuidanceSeat != null && guidance == null) return false;
            bool next = partition.Index + 1 < partition.Stages.Length;
            bool passage = parameters.Passage != null;
            if (next || passage)
            {
                var policy = parameters.Pipeline.Limits ?? new PipelineRuntimeLimits();
                long remaining = (long)(next ? policy.MaxActivationMiB : policy.MaxOutputMiB) << 20;
                int maximum = next && partition.Index == 0 && partition.Stages.Length >= 3 && !passage
                    ? Math.Min(partition.MaxWindows, policy.MaxParallelWindows) : 1;
                if (total < 1 || total > maximum || metrics.InputUnits != 0 || metrics.OutputUnits != 0) return false;
                for (int i = 0; i < total; i++)
                {
                    var boundary = outputs[i];
                    if (Field(boundary, "tensorName") != (next ? PipelinePartition.OutputName(i, total) : "audio") ||
                        Field(boundary, "payloadType") != "Binary" || Field(boundary, "fileUrl") == null ||
                        Field(boundary, "format") != (next ? "igpa" : "wav") ||
                        Field(boundary, "sha256") is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
                        !boundary.TryGetProperty("bytes", out var size) || size.ValueKind != JsonValueKind.Number ||
                        !size.TryGetInt64(out long bytes) || bytes <= 0 || bytes > remaining) return false;
                    remaining -= bytes;
                }
                return true;
            }
        }
        foreach (var target in parameters.Pipeline.Outputs)
        {
            var output = outputs.EnumerateArray().FirstOrDefault(v => Field(v, "tensorName") == target.Name);
            if (output.ValueKind != JsonValueKind.Object) return false;
            if (target.Kind is "audio" or "image" or "binary")
            {
                if (Field(output, "format") != target.Format || Field(output, "fileUrl") == null ||
                    Field(output, "payloadType") != "Binary") return false;
            }
            else
            {
                // Dense tensors can exceed the inline SignalR result budget. ValidOutputs verified ownership.
                if (target.Kind == "json" && Field(output, "fileUrl") != null &&
                    Field(output, "format") == "json" && Field(output, "payloadType") == "Binary") continue;
                if (Field(output, "payload") is not { } payload || Field(output, "fileUrl") != null ||
                    Field(output, "payloadType") != (target.Kind == "json" ? "Json" : "Text")) return false;
                if (target.Kind == "json") using (JsonDocument.Parse(payload)) { }
            }
        }
        if (Templates.Application.ModelRuns.UsesTokenPricing(parameters.Pipeline.Pipeline))
        {
            if (metrics.InputUnits < 1 || metrics.InputUnits >
                Templates.Application.ModelRuns.PromptLimit(parameters.Inputs, parameters.Pipeline.Limits) ||
                metrics.OutputUnits < 1 || metrics.OutputUnits > parameters.Pipeline.MaxNewTokens) return false;
        }
        return true;
    }

    private static bool ValidCodes(LeaseSnapshot work, Guid id, JsonElement spec, JsonElement outputs)
    {
        if (work.Type != TaskType.Inference || outputs.ValueKind != JsonValueKind.Array ||
            !spec.TryGetProperty("codebookFiles", out var n) || n.ValueKind != JsonValueKind.Number ||
            !n.TryGetInt32(out int count) || count < 1 || outputs.GetArrayLength() - 1 != count ||
            Field(outputs[0], "tensorName") != "stage" ||
            !ValidLanguageOutput(work, id, outputs[0], "stage", Field(outputs[0], "fileUrl"))) return false;
        for (int i = 0; i < count; ++i)
        {
            var value = outputs[i + 1];
            string name = PipelinePartition.OutputName(i, count);
            if (Field(value, "tensorName") != name || Field(value, "payloadType") != "Binary" ||
                Field(value, "format") != "igpa" || Field(value, "sha256") is not { Length: 64 } hash ||
                !hash.All(char.IsAsciiHexDigit) || !value.TryGetProperty("bytes", out var size) ||
                size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out long bytes) || bytes <= 0 ||
                !ArtifactReference.IsFor(Field(value, "fileUrl"), work.TaskId, id, TaskUploadFileType.Output, name, "igpa"))
                return false;
        }
        return true;
    }

    private static bool ValidLanguageOutput(LeaseSnapshot work, Guid id, JsonElement output, string name, string? file)
    {
        var type = Field(output, "payloadType");
        if (name == "adapter")
            return work.Type == TaskType.Train && type == "Binary" && Field(output, "format") == "safetensors" &&
                ArtifactReference.IsFor(file, work.TaskId, id, TaskUploadFileType.Output, "adapter", "safetensors");
        if (!string.IsNullOrEmpty(file) || Field(output, "payload") is not { } payload) return false;
        if (name == "text") return work.Type == TaskType.Inference && work.ShardIndex == 0 && type == "Text";
        if (name == "texts" && work.Type == TaskType.Inference && work.ShardIndex == 0 && type == "Json")
        {
            using var batch = JsonDocument.Parse(payload);
            return batch.RootElement.ValueKind == JsonValueKind.Array && batch.RootElement.GetArrayLength() is > 0 and <= 128 &&
                   batch.RootElement.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String);
        }
        if (name != "stage" || type != "Json") return false;
        using var report = JsonDocument.Parse(payload);
        return report.RootElement.ValueKind == JsonValueKind.Object;
    }

    private static string? Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Only pre-migration work without an accepted schedule can use the grandfathered rates.
    internal static decimal CalculateCost(TimeSpan duration, string device, long memoryGBytes)
    {
        var rate = device switch { "gpu" => 0.0005m, "npu" => 0.0006m, _ => 0.0002m };
        var multiplier = memoryGBytes switch
        {
            >= 64 => 1.7m,
            >= 32 => 1.5m,
            >= 16 => 1.3m,
            >= 8 => 1.2m,
            _ => 1.0m
        };
        var seconds = (decimal)duration.Ticks / TimeSpan.TicksPerSecond;
        return Math.Round(rate * seconds * multiplier, 4, MidpointRounding.AwayFromZero);
    }
}
