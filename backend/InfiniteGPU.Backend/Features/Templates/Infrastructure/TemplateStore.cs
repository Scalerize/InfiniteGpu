using System.Linq.Expressions;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class TemplateStore(AppDbContext db, RunContext scope, IOptions<InferenceOptions> limits) : ITemplateCatalog
{
    private sealed record VersionRow(string Name, int Version, string Json, bool Imported);
    private static readonly Func<AppDbContext, string, Guid, Guid?, CancellationToken, Task<VersionRow?>> Active =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, Guid? key, CancellationToken ct) =>
            (from t in d.RequestTemplates
             from v in t.Versions
             where t.Id == id && t.UserId == user && t.State == TemplateState.Published &&
                d.Users.Any(u => u.Id == user && u.IsActive) &&
                t.PublishedVersion == v.Version && t.ApiKeyId == key && t.Kind == (key == null ? TemplateKind.Studio : TemplateKind.Api)
             select new VersionRow(t.Name, v.Version, v.DefinitionJson, t.LegacyTaskId == t.Id)).SingleOrDefault());

    private static readonly Expression<Func<Data.Entities.Task, RunTicket>> Ticket = Project(false);
    private static readonly Expression<Func<Data.Entities.Task, RunTicket>> Continuation = Project(true);

    // Keep historical prompts and local results out of polling, replay and cancellation queries.
    private static Expression<Func<Data.Entities.Task, RunTicket>> Project(bool includeContext) => t =>
        new RunTicket(t.Id, t.TemplateId, t.TemplateVersion, t.RequestHash, t.Status,
            t.EstimatedCost, t.ChargedUsd, t.CreatedAt, t.Synthetic, t.Type == TaskType.Train,
            t.Type == TaskType.Train && t.Status == InfiniteGPU.Contracts.Models.TaskStatus.Completed &&
                t.Subtasks.Any(s => s.Cooperative && s.ReplacedById == null),
            t.Status == InfiniteGPU.Contracts.Models.TaskStatus.Completed && t.ToolRootId != null ? t.ToolPolicyJson : null,
            includeContext ? t.ToolContextJson : null, t.ToolRootId);

    private static readonly Func<AppDbContext, string, Guid?, string, CancellationToken, Task<RunTicket?>> ByReplay =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid? key, string replay, CancellationToken ct) =>
            d.Tasks.Where(t => t.UserId == owner && t.User.IsActive && t.BillingKeyId == key && t.ReplayKey == replay)
                .Select(Ticket).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid?, Guid, CancellationToken, Task<RunTicket?>> ById =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid? key, Guid id, CancellationToken ct) =>
            d.Tasks.TagWith("ProgrammaticAccess.Ticket").Where(t => t.Id == id && t.UserId == owner &&
                t.User.IsActive && t.BillingKeyId == key)
                .Select(Ticket).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid?, Guid, CancellationToken, Task<RunTicket?>> ByParent =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid? key, Guid id, CancellationToken ct) =>
            d.Tasks.TagWith("ProgrammaticAccess.Continuation").Where(t => t.Id == id && t.UserId == owner &&
                t.User.IsActive && t.BillingKeyId == key && t.ToolRootId != null &&
                t.Status == InfiniteGPU.Contracts.Models.TaskStatus.Completed).Select(Continuation).SingleOrDefault());

    public async Task<RunTicket> ContinuationAsync(string owner, Guid id, CancellationToken ct) =>
        await ByParent(db, owner, scope.KeyId, id, ct) ?? throw new KeyNotFoundException();

    public async Task<Blueprint> ResolveAsync(string owner, Guid id, CancellationToken ct)
    {
        // Keep unknown IDs and templates assigned to other keys indistinguishable.
        if (scope.KeyId == null && scope.StudioTurn == null || await Active(db, owner, id, scope.KeyId, ct) is not { } result)
            throw new AdmissionException(404, "Template unavailable. Check the template ID and make sure it is published with this API key.");
        scope.TemplateId = id;
        scope.TemplateQueueLimit = limits.Value.MaxQueuedPerTask;
        scope.Version = result.Version;
        return new Blueprint(id, result.Name, result.Version, ReadDefinition(result.Json, result.Version, result.Imported));
    }

    internal static TemplateDefinition ReadDefinition(string json, int version, bool imported)
    {
        var definition = JsonSerializer.Deserialize<TemplateDefinition>(json, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing template definition.");
        // The initial SQL import omitted maxItems. Preserve its batch size without editing a
        // published revision or overriding a limit explicitly saved in any template.
        if (!imported || version != 1 || definition.Source != "onnx" ||
            definition.Partitioning?.Enabled == true || definition.MaxItems != 1) return definition;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().Any(p => p.Name.Equals("maxItems", StringComparison.OrdinalIgnoreCase))
            ? definition : definition with { MaxItems = 1024 };
    }

    public async Task<RunTicket> TicketAsync(string owner, Guid id, CancellationToken ct) =>
        await ById(db, owner, scope.KeyId, id, ct) ?? throw new KeyNotFoundException();

    public async Task<RunTicket?> ReplayAsync(string owner, CancellationToken ct)
    {
        if (scope.ReplayKey == null) return null;
        var ticket = await ByReplay(db, owner, scope.KeyId, scope.ReplayKey, ct);
        if (ticket != null && ticket.Digest != scope.RequestHash)
            throw new AdmissionException(409, "The idempotency key already belongs to a different request.");
        return ticket;
    }

    internal static RequestTemplate ConvertLegacy(Data.Entities.Task job, Guid? key, OnnxPackageDto? package = null,
        PartitioningOptionsDto? partitioning = null, KernelProfileDto? kernelProfile = null)
    {
        var definition = new TemplateDefinition("onnx", job.OnnxModelBlobUri!,
            job.InferenceBindings.Select(i => new ModelField(i.TensorName, i.PayloadType.ToString().ToLowerInvariant())).ToArray(),
            job.OutputBindings.Select(o => new ModelField(o.TensorName, o.PayloadType.ToString().ToLowerInvariant(), o.FileFormat)).ToArray(),
            MaxItems: partitioning?.Enabled == true ? 1 : 1024, Partitioning: partitioning, Resources: new TaskResourceRequirementsDto
            {
                RamBytes = job.RequiredRamBytes, DiskBytes = job.RequiredDiskBytes, OnnxPackage = package,
                KernelProfile = kernelProfile,
                MinimumComputeTops = job.RequiredComputeTops, MinimumNetworkMbps = job.RequiredNetworkMbps,
                SafetyFactor = job.ResourceSafetyFactor
            });
        var name = job.Name ?? "ONNX inference";
        return new RequestTemplate
        {
            Id = job.Id, LegacyTaskId = job.Id, UserId = job.UserId, Name = name[..Math.Min(name.Length, 128)],
            State = TemplateState.Published, ApiKeyId = key, PublishedVersion = 1, Revision = 1,
            UpdatedAtUtc = job.CreatedAt, Versions = [new TemplateVersion { TemplateId = job.Id, Version = 1,
                CreatedAtUtc = job.CreatedAt, DefinitionJson = JsonSerializer.Serialize(definition, JsonSerializerOptions.Web) }]
        };
    }

    internal static readonly Func<AppDbContext, string, DateTime, IAsyncEnumerable<Guid>> CurrentKeys =
        EF.CompileAsyncQuery((AppDbContext d, string owner, DateTime now) =>
            d.ApiKeys.Where(k => k.UserId == owner && k.IsActive && !k.TemplatesOnly &&
                    (k.ExpiresAtUtc == null || k.ExpiresAtUtc > now))
                .OrderBy(k => k.Id).Select(k => k.Id).Take(2));
}
