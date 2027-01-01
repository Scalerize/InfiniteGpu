using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Pricing.Application;

/// <summary>Scoped admission facts set only by server handlers after authentication.</summary>
public sealed class RunContext
{
    internal RunTarget Target { get; set; }
    internal Delegation.Infrastructure.RegionGrant? Region { get; set; }
    // A direct API key can submit an uninspected graph through either public endpoint.
    // Saved templates and the desktop keep their declared compatibility requirements.
    internal KernelProfileDto? DefaultGraphProfile =>
        KeyId.HasValue && !TemplateId.HasValue ? KernelRuntimeDto.Current.Profile : null;

    internal bool Personal
    {
        get => Target == RunTarget.Personal;
        init => Target = value ? RunTarget.Personal : RunTarget.Network;
    }
    internal bool Mixed => Target == RunTarget.Mixed;

    // Keep unit limits, timing and work validation intact for personal receipts.
    internal Domain.FrozenPrice PriceForTarget(Domain.FrozenPrice price) =>
        Personal ? price with { InputRate = 0m, OutputRate = 0m } : price;

    internal StudioTurn? StudioTurn { get; set; }
    internal string? ToolPolicyJson { get; set; }
    internal string? ToolContextJson { get; set; }
    internal Guid? ToolRootId { get; set; }
    internal Guid? PreviousToolTaskId { get; set; }
    internal OpenAI.Domain.ChatTurn[]? StudioMessages { get; set; }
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
