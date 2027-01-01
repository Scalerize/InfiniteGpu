using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record Blueprint(Guid Id, string Name, int Version, TemplateDefinition Definition);
internal sealed record RunTicket(Guid TaskId, Guid? TemplateId, int? TemplateVersion, string? Digest,
    State Status, decimal Maximum, decimal? Charged, DateTime CreatedAt, bool Synthetic,
    [property: System.Text.Json.Serialization.JsonIgnore] bool Training,
    [property: System.Text.Json.Serialization.JsonIgnore] bool Adapter,
    [property: System.Text.Json.Serialization.JsonIgnore] string? ToolPolicyJson = null,
    [property: System.Text.Json.Serialization.JsonIgnore] string? ToolContextJson = null,
    [property: System.Text.Json.Serialization.JsonIgnore] Guid? ToolRootId = null);
internal sealed record TemplateSignatureDto(Guid Id, string Name, int Version, string Source,
    IEnumerable<ModelField> Inputs, ModelField[] Outputs, int MaxItems,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool AllowTools = false);

internal interface ITemplateCatalog
{
    Task<Blueprint> ResolveAsync(string owner, Guid id, CancellationToken ct);
    Task<RunTicket?> ReplayAsync(string owner, CancellationToken ct);
    Task<RunTicket> TicketAsync(string owner, Guid id, CancellationToken ct);
    Task<RunTicket> ContinuationAsync(string owner, Guid id, CancellationToken ct);
}
