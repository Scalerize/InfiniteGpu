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
    string? PreviousResult, bool Cooperative, Guid? GroupId, bool RequiresGpu, bool RequiresNpu, WorkerLease Lease)
{
    public bool Active(DateTime now) => Released is null && Expiry > now &&
        Status is SubtaskStatus.Executing or SubtaskStatus.Assigned;
}

internal sealed record AcceptedResult(string Json, double Seconds, decimal ProviderAmount, bool Compiler)
{
    public decimal RequesterAmount => ProviderAmount * 1.2m;
}

/// <summary>Checks reported work against the acquired lease. No amounts supplied by a worker are trusted.</summary>
internal static class CompletionPolicy
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool TrySerialize(SubmitResultDto result, WorkerLease lease, int limit, out string json)
    {
        json = string.Empty;
        if (!lease.IsValid || result.SubtaskId != lease.SubtaskId || result.LeaseId != lease.LeaseId ||
            result.Metrics is null || result.Outputs is null) return false;
        try
        {
            // The private lease capability is deliberately absent from the requester's result.
            json = JsonSerializer.Serialize(new
            {
                result.SubtaskId, result.CompletedAtUtc, result.Metrics, result.Outputs
            }, Json);
            return Encoding.UTF8.GetByteCount(json) <= limit;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static AcceptedResult? Validate(
        LeaseSnapshot work, Guid subtaskId, ExecutionMetricsDto metrics, string json, DateTime now)
    {
        if (!work.Active(now) || work.Ram <= 0 ||
            !double.IsFinite(metrics.DurationSeconds) || metrics.DurationSeconds < 0 ||
            metrics.DurationSeconds > (now - work.Acquired).TotalSeconds ||
            !double.IsFinite(metrics.MemoryGBytes) || metrics.MemoryGBytes < 0 ||
            metrics.MemoryGBytes > work.Ram / 1_073_741_824d + 0.000001d)
            return null;

        try
        {
            using var spec = JsonDocument.Parse(work.Spec);
            var mode = Field(spec.RootElement, "runMode");
            if (work.Cooperative != (mode == "language-stage")) return null;
            var compiler = mode == "compile";
            var reported = metrics.Device?.Trim().ToLowerInvariant();
            var registered = work.ProviderType?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(reported)) return null;

            // Both the compiler and the parameter reducer use the CPU regardless of the ONNX inference backend.
            var device = (mode, reported) switch
            {
                ("compile", "compiler-cpu" or "cpu") => "cpu",
                ("training-aggregate", "local-sgd-aggregator" or "cpu") => "cpu",
                ("compile" or "training-aggregate", _) => null,
                ("language-stage" or "training", "cpu") => "cpu",
                ("language-stage" or "training", _) => null,
                (_, "cpu") when !work.RequiresGpu && !work.RequiresNpu => "cpu",
                (_, "gpu") when !work.RequiresNpu && registered == "gpu" && work.Gpu => "gpu",
                (_, "npu") when !work.RequiresGpu && work.Npu &&
                    (registered == "npu" || registered == "gpu" && work.RequiresNpu) => "npu",
                _ => null
            };
            if (device is null) return null;
            using var result = JsonDocument.Parse(json);
            if (!ValidOutputs(work, subtaskId, mode, result.RootElement.GetProperty("outputs"))) return null;
            var price = CalculateCost(TimeSpan.FromSeconds(metrics.DurationSeconds), device, (long)metrics.MemoryGBytes);
            return new AcceptedResult(json, metrics.DurationSeconds, price, compiler);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ValidOutputs(LeaseSnapshot work, Guid subtaskId, string? mode, JsonElement outputs)
    {
        if (outputs.ValueKind != JsonValueKind.Array) return false;
        if (mode == "compile") return outputs.GetArrayLength() == 0;
        if (outputs.GetArrayLength() == 0) return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in outputs.EnumerateArray())
        {
            var name = Field(output, "tensorName");
            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)) return false;
            var file = Field(output, "fileUrl");
            if (work.Cooperative)
            {
                if (!ValidLanguageOutput(work, subtaskId, output, name, file)) return false;
                continue;
            }
            if (string.IsNullOrEmpty(file))
            {
                if (work.Type == TaskType.Train && name == "updated_weights" ||
                    !output.TryGetProperty("payload", out var value) ||
                    value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                    Field(output, "payloadType")?.Equals("Binary", StringComparison.OrdinalIgnoreCase) == true)
                    return false;
                continue;
            }

            var format = Field(output, "format") ?? Field(output, "fileFormat");
            if (string.IsNullOrWhiteSpace(format) || format.Length > 50) return false;
            if (work.Type == TaskType.Train && name == "updated_weights")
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
            return seen.Contains("stage") && (work.Type == TaskType.Train
                ? seen.Contains("adapter") : work.ShardIndex != 0 || (seen.Contains("text") ^ seen.Contains("texts")));
        if (work.Type == TaskType.Train) return seen.Contains("updated_weights");
        using var parameters = JsonDocument.Parse(work.Parameters);
        if (parameters.RootElement.ValueKind == JsonValueKind.Object &&
            parameters.RootElement.TryGetProperty("inference", out var inference) &&
            inference.ValueKind == JsonValueKind.Object &&
            inference.TryGetProperty("outputs", out var bindings) && bindings.ValueKind == JsonValueKind.Array)
        {
            foreach (var expected in bindings.EnumerateArray())
            {
                if (Field(expected, "tensorName") is not { } expectedName || !seen.Contains(expectedName)) return false;
            }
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

    // Existing rates, tiers, precision and requester markup are intentionally unchanged.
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
        return Math.Round(rate * (decimal)duration.TotalSeconds * multiplier, 4, MidpointRounding.AwayFromZero);
    }
}
