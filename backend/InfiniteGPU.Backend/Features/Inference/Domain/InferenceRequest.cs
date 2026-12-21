using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Inference.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Inference.Domain;

internal sealed record Definition(Guid Id, string Model, List<Input> Inputs, List<Output> Outputs);
internal sealed record Input(string TensorName, InferencePayloadType PayloadType);
internal sealed record Output(string TensorName, InferencePayloadType PayloadType, string? FileFormat);
internal sealed record Execution(Guid Id, int Index, string Request, string Parameters, string Spec);
internal sealed record Submission(Guid TaskId, Guid? Batch, string Key, Execution[] Jobs, ArtifactAddress[] Files);
internal sealed record Accepted(Guid? Batch, Guid[] Ids, bool Replay);
internal sealed record Snapshot(Guid Id, Guid TaskId, SubtaskStatus Status, string? Results, string? Failure, Guid? LeaseId);

internal sealed class InvalidRequest(string message) : Exception(message);
internal sealed class InconsistentReplay : Exception;
internal sealed class InsufficientBalance : Exception;
internal sealed class QueueFull : Exception;

internal static class InferenceRequest
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32
    };

    internal static Submission Create(Definition model, string? requestedKey, bool batch,
        IReadOnlyList<SubmitInferenceRequest> items, int maxPayloadBytes, int maxFiles)
    {
        if (items is not { Count: >= 1 and <= 1024 } || !batch && items.Count != 1)
            throw new InvalidRequest("Submit between 1 and 1024 examples.");
        if (model.Inputs.Count == 0) throw new InvalidRequest("No input tensors configured.");
        string key = string.IsNullOrWhiteSpace(requestedKey) ? Guid.NewGuid().ToString("N") : requestedKey.Trim();
        if (key.Length > (batch ? 123 : 128) || key.Any(char.IsControl))
            throw new InvalidRequest("The requestId must be printable and fit the work identifier.");
        var inputs = model.Inputs.ToDictionary(i => i.TensorName, StringComparer.Ordinal);
        var jobs = new Execution[items.Count];
        var files = new HashSet<ArtifactAddress>();
        long total = 0;
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index]?.Bindings is not { } bindings || bindings.Count != inputs.Count)
                throw new InvalidRequest("Provide each configured input exactly once.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var binding in bindings)
            {
                if (binding is null || string.IsNullOrWhiteSpace(binding.TensorName) ||
                    !names.Add(binding.TensorName) || !inputs.TryGetValue(binding.TensorName, out var input) ||
                    input.PayloadType != binding.PayloadType)
                    throw new InvalidRequest("The input name or type does not match the model.");
                if (input.PayloadType == InferencePayloadType.Binary)
                {
                    if (binding.Payload != null || !ArtifactReference.TryParse(binding.FileUrl, out var address) ||
                        address.TaskId != model.Id || address.FileType != TaskUploadFileType.Input ||
                        address.InputName != binding.TensorName)
                        throw new InvalidRequest("Upload binary inputs to this task before inference.");
                    files.Add(address);
                    if (files.Count > maxFiles) throw new InvalidRequest("Too many distinct binary inputs.");
                }
                else
                {
                    if (!string.IsNullOrEmpty(binding.FileUrl) || string.IsNullOrEmpty(binding.Payload))
                        throw new InvalidRequest("Supply an inline payload for text or JSON.");
                    if (input.PayloadType == InferencePayloadType.Json)
                    {
                        try
                        {
                            using var document = JsonDocument.Parse(binding.Payload, new JsonDocumentOptions { MaxDepth = 32 });
                            if (document.RootElement.ValueKind is JsonValueKind.Null)
                                throw new InvalidRequest("A null JSON value is not a tensor.");
                        }
                        catch (JsonException) { throw new InvalidRequest("Invalid JSON tensor."); }
                    }
                }
            }

            var spec = JsonSerializer.Serialize(new { runMode = "inference", onnxModelUrl = model.Model,
                taskType = TaskType.Inference }, Json);
            // Each batch item already carries a complete example. Do not slice it again on the worker.
            var parameters = JsonSerializer.Serialize(new { inference = new
            {
                bindings = bindings.OrderBy(b => b.TensorName, StringComparer.Ordinal),
                outputs = model.Outputs
            } }, Json);
            total += Encoding.UTF8.GetByteCount(parameters);
            if (total > maxPayloadBytes) throw new InvalidRequest("The combined input payload exceeds the configured limit.");
            jobs[index] = new Execution(Guid.NewGuid(), index, batch ? $"{key}:{index}" : key, parameters, spec);
        }
        return new Submission(model.Id, batch ? Guid.NewGuid() : null, key, jobs, files.ToArray());
    }
}
