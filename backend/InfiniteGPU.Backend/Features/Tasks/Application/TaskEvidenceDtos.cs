using System.Text.Json.Serialization;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Tasks.Application;

internal sealed record TaskReceiptDto(Guid TaskId, State Status, Guid? TemplateId, int? Version, bool Synthetic,
    string? Unit, string? Profile, string? RateVersion, int ItemCount, string MaximumUsd, string ReservedUsd,
    string ChargedUsd, string ProviderUsd, string FeeUsd, bool TransfersBilled, IReadOnlyList<ReceiptLineDto> Lines,
    int? MaxTrainingSteps = null, int? BilledTrainingSteps = null);

internal sealed record ReceiptLineDto(Guid SubtaskId, string? Engine, string? Phase, int? InputUnits,
    int? OutputUnits, long? RamBytes, long? VideoBytes, decimal? ActiveSeconds, decimal? NormalizedSeconds,
    decimal? Speed, decimal? MemoryFactor, decimal? Weight, string ChargedUsd, string ProviderUsd, bool OwnDevice)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortableProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RegionPhase { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ExecutionIncident>))]
internal enum ExecutionIncident { Error, Interrupted, Cancelled, Stopped }

internal sealed record TaskTopologyDto(Guid TaskId, State Status, bool Synthetic, int Devices, IReadOnlyList<ExecutionNodeDto> Nodes);

internal sealed record DecoderNodeDto(bool StreamWeights, bool PhaseWeights, bool SliceWeightRows,
    int? Part, int? Parts, int? Heads, int? Neurons, int? Tokens);

internal sealed record ExecutionNodeDto(Guid SubtaskId, string? Pc, SubtaskStatus Status, int Progress,
    string Phase, int Level, int? FirstLayer, int? LastLayer, int? Round, int? Stage, int ItemIndex, int ItemCount,
    Guid? ReplacedBy, int Attempt, IReadOnlyList<Guid> Predecessors, double? DurationSeconds, string ChargedUsd,
    ExecutionIncident? Incident,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DecoderNodeDto? Decoder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RegionPhase = null);
