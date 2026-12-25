using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class TemplateAdministration(AppDbContext db, TimeProvider time) : ITemplateAdministration
{
    // Lifecycle operations advance the concurrency token, only edits advance the model version.
    private static readonly Func<AppDbContext, string, Guid, CancellationToken, Task<int>> LatestVersion =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, CancellationToken ct) =>
            d.RequestTemplates.Where(t => t.Id == id && t.UserId == user)
                .Select(t => t.Versions.Max(v => v.Version)).Single());

    private sealed record Revision(int Version, string Json);

    private static readonly Func<AppDbContext, string, Guid?, int, IAsyncEnumerable<TemplateSummaryDto>> List =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid? id, int skip) =>
            d.RequestTemplates.Where(t => t.UserId == user && t.Kind == TemplateKind.Api && (id == null ? t.State != TemplateState.Archived : t.Id == id))
                .OrderByDescending(t => t.UpdatedAtUtc).ThenBy(t => t.Id).Skip(skip).Take(51)
                .Select(t => new TemplateSummaryDto(t.Id, t.Name, t.State, t.ApiKeyId, t.Revision, t.PublishedVersion,
                    t.Versions.Max(v => v.Version), t.UpdatedAtUtc, d.Tasks.LongCount(r => r.TemplateId == t.Id &&
                        r.UserId == user), t.LegacyTaskId)));

    private static readonly Func<AppDbContext, string, Guid, int?, CancellationToken, Task<Revision?>> Definition =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid template, int? version, CancellationToken ct) =>
            (from t in d.RequestTemplates
             from v in t.Versions
             where t.UserId == owner && t.Id == template && (version == null || v.Version == version)
             orderby v.Version descending
             select new Revision(v.Version, v.DefinitionJson)).FirstOrDefault());

    private static readonly Func<AppDbContext, string, Guid, DateTime, CancellationToken, Task<bool>> ValidKey =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid id, DateTime now, CancellationToken ct) =>
            d.ApiKeys.Any(k => k.UserId == owner && k.Id == id && k.IsActive &&
                (k.ExpiresAtUtc == null || k.ExpiresAtUtc > now)));

    public async Task<TemplateListDto> ListAsync(string owner, int offset, CancellationToken ct)
    {
        if (offset is < 0 or > 100000) throw new AdmissionException(400, "Invalid offset.");
        var rows = await List(db, owner, null, offset).ToArrayAsync(ct);
        return new TemplateListDto(rows.Take(50), rows.Length > 50 ? offset + 50 : null);
    }

    public async Task<TemplateDetailsDto> ReadAsync(string owner, Guid id, int? version, CancellationToken ct)
    {
        var summary = await List(db, owner, id, 0).SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException();
        var record = await Definition(db, owner, id, version, ct) ?? throw new KeyNotFoundException();
        return new TemplateDetailsDto(summary, record.Version,
            TemplateStore.ReadDefinition(record.Json, record.Version, summary.LegacyTaskId == id));
    }

    public Task<TemplateEditedDto> SaveAsync(string user, Guid? id, EditTemplate request, CancellationToken ct)
    {
        var name = request.Name;
        var definition = request.Definition;
        Guid template = id ?? Guid.NewGuid();
        var revision = id == null ? 1 : checked(request.Revision + 1);
        var now = time.GetUtcNow().UtcDateTime;
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await ApiKeyAdministration.LockOwnerAsync(db, user, token)) throw new UnauthorizedAccessException();
            if (request.KeyId is Guid key && !await ValidKey(db, user, key, now, token)) throw new KeyNotFoundException();
            if (!id.HasValue)
            {
                db.RequestTemplates.Add(new RequestTemplate
                {
                    Kind = request.Kind, State = request.Kind == TemplateKind.Studio ? TemplateState.Published : TemplateState.Draft,
                    PublishedVersion = request.Kind == TemplateKind.Studio ? 1 : null,
                    Id = template, UserId = user, Name = name, ApiKeyId = request.KeyId, UpdatedAtUtc = now, Revision = revision
                });
            }
            else
            {
                var changed = await db.RequestTemplates.Where(t => t.UserId == user && t.Id == template && t.Kind == request.Kind &&
                        t.Revision == request.Revision && t.State != TemplateState.Archived)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Revision, revision)
                        .SetProperty(t => t.PublishedVersion, t => t.Kind == TemplateKind.Studio ? t.PublishedVersion + 1 : t.PublishedVersion)
                        .SetProperty(t => t.Name, name).SetProperty(t => t.UpdatedAtUtc, now)
                        .SetProperty(t => t.ApiKeyId, t => t.PublishedVersion == null ? request.KeyId : t.ApiKeyId), token);
                if (changed != 1) throw new AdmissionException(409, "Template version or state changed.");
            }
            var version = id.HasValue ? checked(1 + await LatestVersion(db, user, template, token)) : 1;
            db.TemplateVersions.Add(new TemplateVersion { TemplateId = template, Version = version, CreatedAtUtc = now,
                DefinitionJson = JsonSerializer.Serialize(definition, JsonSerializerOptions.Web) });
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
            return new TemplateEditedDto(template, revision, version);
        }, ct);
    }

    public Task<TemplateChangedDto> ChangeAsync(string user, Guid id, PublishTemplate request, TemplateState state, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await ApiKeyAdministration.LockOwnerAsync(db, user, token)) throw new UnauthorizedAccessException();
            if (state == TemplateState.Published && (request.KeyId is not Guid key || !request.Version.HasValue ||
                !await ValidKey(db, user, key, now, token))) throw new AdmissionException(400, "Choose an active key and version.");
            var changed = await db.RequestTemplates.Where(t => t.UserId == user && t.Id == id && t.Kind == TemplateKind.Api && t.Revision == request.Revision &&
                    t.State != TemplateState.Archived &&
                    (state != TemplateState.Published || t.Versions.Any(v => v.Version == request.Version)))
                .ExecuteUpdateAsync(setters =>
                {
                    setters.SetProperty(t => t.Revision, t => t.Revision + 1)
                        .SetProperty(t => t.State, state).SetProperty(t => t.UpdatedAtUtc, now);
                    if (state == TemplateState.Published) setters.SetProperty(t => t.PublishedVersion, request.Version)
                        .SetProperty(t => t.ApiKeyId, request.KeyId);
                }, token);
            if (changed != 1) throw new AdmissionException(409, "Template version or state changed.");
            await tx.CommitAsync(token);
            return new TemplateChangedDto(id, request.Revision + 1, state);
        }, ct);
}
