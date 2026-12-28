using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.MobileProvider;

// Deserialize only fields used to validate an existing lease. Other workload graphs remain opaque.
internal sealed record RegionLease(Guid LeaseId, string ProviderUserId, bool Personal, RegionAssignment Subtask,
    long? GraphBytes);
internal sealed record RegionAssignment(Guid Id, Guid TaskId, TaskType TaskType, string? AssignedProviderId,
    string ParametersJson, RegionGrant ExecutionSpec, RegionRequirements ResourceRequirements,
    RegionState? ExecutionState = null);
internal sealed record RegionState(AutomaticOnnxDto? AutomaticOnnx);
internal sealed record RegionGrant(string RunMode, string? PortableProfile, string OnnxModelUrl,
    string? ExpectedModelSha256, bool SliceInputs, bool CompilerRequiresAccelerator,
    JsonElement? TrainingRound, JsonElement? Compilation, JsonElement? TrainConfig, JsonElement? Language,
    RegionReuseDto RegionReuse, string? RegionPhase = null, JsonElement? KernelProfile = null,
    JsonElement? CapturedSgd = null, JsonElement? SgdBatch = null);
internal sealed record RegionRequirements(long RamBytes, long VideoMemoryBytes, long DiskBytes,
    bool RequiresGpu, bool RequiresNpu);
internal sealed record RegionSettings(RegionBindings Inference);
internal sealed record RegionBindings(Port[] Bindings, Port[] Outputs);
internal sealed record Port(string TensorName, string PayloadType, string? FileUrl, string? FileFormat, JsonElement? Payload);
internal sealed record UploadBody(Guid TaskId, Guid SubtaskId, Guid LeaseId, int FileType, string InputName, string FileExtension);
internal sealed record UploadTicket(string BlobUri, Uri UploadUri, DateTimeOffset ExpiresAtUtc);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    MaxDepth = 32, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RegionLease))]
[JsonSerializable(typeof(RegionSettings))]
[JsonSerializable(typeof(UploadBody))]
[JsonSerializable(typeof(UploadTicket))]
[JsonSerializable(typeof(OutputReceipt[]))]
[JsonSerializable(typeof(PhoneSharingStatus))]
[JsonSerializable(typeof(ShareSettings))]
[JsonSerializable(typeof(HardwareCapabilitiesDto))]
[JsonSerializable(typeof(AvailableCapacityDto))]
[JsonSerializable(typeof(SubmitResultDto))]
[JsonSerializable(typeof(FailedResultDto))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(int))]
internal partial class ProviderJson : JsonSerializerContext;
