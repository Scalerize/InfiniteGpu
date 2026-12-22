using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using Microsoft.EntityFrameworkCore;
using TemplateUpload = InfiniteGPU.Backend.Data.Entities.TemplateUpload;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class ModelUploadStore(AppDbContext db, TaskArtifactStorage storage, TimeProvider time) : IModelUploads
{
    private static readonly Func<AppDbContext, Guid, Guid, int, Guid[], DateTime, IAsyncEnumerable<FileRow>> Files =
        EF.CompileAsyncQuery((AppDbContext d, Guid key, Guid template, int version, Guid[] ids, DateTime now) =>
            d.TemplateUploads.Where(u => ids.Contains(u.Id) && u.TemplateId == template && u.ApiKeyId == key &&
                    u.Version == version && u.ExpiresUtc > now && u.TaskId == null)
                .Select(u => new FileRow(u.Id, u.Field, u.Artifact)));

    // Version zero denotes an ephemeral upload group. Published versions are strictly positive.
    private static readonly Func<AppDbContext, Guid, Guid, DateTime, CancellationToken, Task<Source?>> DirectModel =
        EF.CompileAsyncQuery((AppDbContext d, Guid key, Guid id, DateTime now, CancellationToken ct) =>
            d.TemplateUploads.Where(u => u.Id == id && u.ApiKeyId == key && u.Version == 0 &&
                    u.Field == "model" && u.ExpiresUtc > now && u.TaskId == null)
                .Select(u => new Source(u.TemplateId, u.Artifact)).SingleOrDefault());

    public Task<Source?> FindModelAsync(Guid key, Guid id, CancellationToken ct) =>
        DirectModel(db, key, id, time.GetUtcNow().UtcDateTime, ct);

    public IAsyncEnumerable<FileRow> FindFiles(Guid key, Guid source, int version, Guid[] ids) =>
        Files(db, key, source, version, ids, time.GetUtcNow().UtcDateTime);

    public Task<long> SizeAsync(ArtifactAddress address, string owner, CancellationToken ct) =>
        storage.SizeAsync(address, owner, ct);

    public async Task<UploadTicket> StageAsync(string owner, Guid key, ArtifactAddress address, int version,
        CancellationToken ct)
    {
        var upload = await storage.UploadAsync(address, owner, null, ct);
        db.TemplateUploads.Add(new TemplateUpload
        {
            Id = address.SubtaskId, TemplateId = address.TaskId, Version = version, ApiKeyId = key,
            Field = address.InputName, Artifact = address.ToString(), ExpiresUtc = upload.Expires.UtcDateTime
        });
        return new UploadTicket(upload.Uri.AbsoluteUri, upload.Expires);
    }

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
