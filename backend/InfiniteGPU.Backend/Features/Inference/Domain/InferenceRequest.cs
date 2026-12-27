using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Inference.Domain;

internal sealed record Definition(Guid Id, string Model, List<Input> Inputs, List<Output> Outputs);
internal sealed record Input(string TensorName, InferencePayloadType PayloadType, string? Format = null, long? MaxBytes = null)
{
    internal bool Accepts(string extension) => string.IsNullOrEmpty(Format) ||
        Format.Split(',').Contains(extension, StringComparer.OrdinalIgnoreCase);
}
internal sealed record Output(string TensorName, InferencePayloadType PayloadType, string? FileFormat);
internal sealed record DeferredOnnx(long InputBytes, int Examples)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutomaticBatches { get; init; }
}
internal sealed record InferenceSpec(string RunMode, string OnnxModelUrl, TaskType TaskType,
    PartitioningOptionsDto? Partitioning = null)
{
    [JsonPropertyOrder(-2)]
    public DeferredOnnx? DeferredOnnx { get; init; }

    [JsonPropertyOrder(-1)]
    public OnnxCompilationDto? Compilation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KernelProfileDto? KernelProfile { get; init; }
}
internal sealed record TensorBinding(string TensorName, InferencePayloadType PayloadType, string? Payload, string? FileUrl);
internal sealed record Execution(Guid Id, int Index, string Parameters, string Spec);
internal sealed record Submission(Guid? Batch, Execution[] Jobs);

internal sealed class InvalidRequest(string message) : Exception(message);

internal static class InferenceRequest
{
    private sealed record InferenceParameters(IEnumerable<TensorBinding> Bindings,
        IReadOnlyList<Output> Outputs);
    private sealed record Envelope(InferenceParameters Inference);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32
    };

    internal static Submission Create(Definition model, IReadOnlyList<IReadOnlyList<TensorBinding>> items,
        int maxPayloadBytes, int maxFiles)
    {
        if (items is not { Count: >= 1 and <= 1024 })
            throw new InvalidRequest("Submit between 1 and 1024 examples.");
        if (model.Inputs.Count == 0) throw new InvalidRequest("No input tensors configured.");
        var inputs = model.Inputs.ToDictionary(i => i.TensorName, StringComparer.Ordinal);
        var jobs = new Execution[items.Count];
        var files = new HashSet<ArtifactAddress>();
        var spec = JsonSerializer.Serialize(new InferenceSpec("inference", model.Model, TaskType.Inference), Json);
        long total = 0;
        for (var index = 0; index < items.Count; index++)
        {
            var bindings = items[index];
            if (bindings.Count != inputs.Count)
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
                        address.InputName != binding.TensorName || !input.Accepts(address.FileExtension))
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

            // Each batch item already carries a complete example. Do not slice it again on the worker.
            var parameters = JsonSerializer.Serialize(new Envelope(new InferenceParameters(
                bindings.OrderBy(b => b.TensorName, StringComparer.Ordinal), model.Outputs)), Json);
            total += Encoding.UTF8.GetByteCount(parameters);
            if (total > maxPayloadBytes) throw new InvalidRequest("The combined input payload exceeds the configured limit.");
            jobs[index] = new Execution(Guid.NewGuid(), index, parameters, spec);
        }
        return new Submission(items.Count > 1 ? Guid.NewGuid() : null, jobs);
    }
}
