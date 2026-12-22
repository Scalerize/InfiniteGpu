using InfiniteGPU.Backend.Data.Entities;

namespace InfiniteGPU.Backend.Features.Pricing.Application;

/// <summary>Scoped admission facts set only by server handlers after authentication.</summary>
public sealed class RunContext
{
    internal Guid? KeyId { get; set; }
    internal bool TemplatesOnly { get; set; }
    internal bool Synthetic { get; set; }
    internal Guid? TemplateId { get; set; }
    internal int? Version { get; set; }
    internal int TemplateQueueLimit { get; set; }
    internal string? ReplayKey { get; set; }
    internal string? RequestHash { get; set; }
    internal Domain.FrozenPrice? Quote { get; set; }
    internal decimal? Ceiling { get; set; }
    internal Guid[] Uploads { get; set; } = [];
    internal Guid? UploadGroup { get; set; }
    internal TaskItem[] Items { get; set; } = [];
}

internal sealed class AdmissionException(int status, string message) : Exception(message)
{
    internal int Status { get; } = status;
}
