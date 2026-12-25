using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace InfiniteGPU.Backend.Data.Entities;

public enum TemplateKind { Api, Studio }
public enum TemplateState { Draft, Published, Paused, Archived }

public sealed class RequestTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [MaxLength(450)] public required string UserId { get; set; }
    [MaxLength(128)] public required string Name { get; set; }
    public Guid? ApiKeyId { get; set; }
    public TemplateKind Kind { get; set; }
    public TemplateState State { get; set; }
    public int Revision { get; set; }
    public int? PublishedVersion { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public Guid? LegacyTaskId { get; set; }
    public ICollection<TemplateVersion> Versions { get; set; } = [];
}

public sealed class TemplateVersion
{
    public Guid TemplateId { get; set; }
    public int Version { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public required string DefinitionJson { get; set; }
}

public sealed class TaskItem
{
    public Guid TaskId { get; set; }
    public int Position { get; set; }
    public Guid? PublicId { get; set; }
    public Guid? ResultSubtaskId { get; set; }
    [MaxLength(128)] public string? RequestId { get; set; }
    public Guid? LegacyTemplateId { get; set; }
    [MaxLength(64)] public string? InputHash { get; set; }
}

public sealed class TemplateUpload
{
    public Guid Id { get; set; }
    public Guid TemplateId { get; set; }
    public int Version { get; set; }
    public Guid ApiKeyId { get; set; }
    [MaxLength(256)] public required string Field { get; set; }
    [MaxLength(2048)] public required string Artifact { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public Guid? TaskId { get; set; }
}
