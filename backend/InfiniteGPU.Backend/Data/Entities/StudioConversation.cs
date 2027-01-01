using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Data.Entities;

public sealed class StudioConversation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TemplateId { get; set; }
    public int Version { get; set; }
    public RequestTemplate Studio { get; set; } = null!;
    [MaxLength(128)] public required string Title { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public bool Archived { get; set; }
    public ICollection<StudioTurn> Turns { get; set; } = [];
}

public sealed class StudioTurn
{
    public Guid ConversationId { get; set; }
    public StudioConversation Conversation { get; set; } = null!;
    public Guid RequestId { get; set; }
    public Guid TaskId { get; set; }
    public Task Task { get; set; } = null!;
    public Guid? LatestTaskId { get; set; }
    public Task? LatestTask { get; set; }
    public bool Stopped { get; set; }
    public int Position { get; set; }
    public required string InputsJson { get; set; }
    public List<string> Artifacts { get; set; } = [];
    public required string Digest { get; set; }
    public bool ContextTrimmed { get; set; }
}
