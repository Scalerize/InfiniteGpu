using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Speech;
using Microsoft.EntityFrameworkCore;
using TemplateUpload = InfiniteGPU.Backend.Data.Entities.TemplateUpload;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class ModelUploadStore(AppDbContext db, TaskArtifactStorage storage, TimeProvider time) : IModelUploads
{
    private static readonly Func<AppDbContext, Guid, Guid, int, Guid[], DateTime, Guid?, IAsyncEnumerable<FileRow>> Files =
        EF.CompileAsyncQuery((AppDbContext d, Guid key, Guid template, int version, Guid[] ids, DateTime now, Guid? root) =>
            d.TemplateUploads.Where(u => ids.Contains(u.Id) && u.TemplateId == template && u.ApiKeyId == key &&
                    u.Version == version && u.TaskId == root && (root != null || u.ExpiresUtc > now))
                .Select(u => new FileRow(u.Id, u.Field, u.Artifact)));

    // Version zero denotes an ephemeral upload group. Published versions are strictly positive.
    private static readonly Func<AppDbContext, Guid, Guid, DateTime, CancellationToken, Task<Source?>> DirectModel =
        EF.CompileAsyncQuery((AppDbContext d, Guid key, Guid id, DateTime now, CancellationToken ct) =>
            d.TemplateUploads.Where(u => u.Id == id && u.ApiKeyId == key && u.Version == 0 &&
                    u.Field == "model" && u.ExpiresUtc > now && u.TaskId == null)
                .Select(u => new Source(u.TemplateId, u.Artifact)).SingleOrDefault());

    public Task<Source?> FindModelAsync(Guid key, Guid id, CancellationToken ct) =>
        DirectModel(db, key, id, time.GetUtcNow().UtcDateTime, ct);

    public IAsyncEnumerable<FileRow> FindFiles(Guid key, Guid source, int version, Guid[] ids, Guid? exchangeRoot) =>
        Files(db, key, source, version, ids, time.GetUtcNow().UtcDateTime, exchangeRoot);

    public async Task<InputMeasurement> MeasureAsync(ArtifactAddress address, string owner, int headerBytes, CancellationToken ct)
    {
        if (headerBytes <= 0 || address.InputName is not ("image" or "video" or "audio"))
            return new(await storage.SizeAsync(address, owner, ct));

        // Use the range response for both the file size and the dimensions. No HEAD round trip.
        var header = await storage.ReadHeaderAsync(address, owner, 0, headerBytes, null, ct);
        if (address.InputName == "audio")
        {
            var result = address.FileExtension.Equals("flac", StringComparison.OrdinalIgnoreCase)
                ? FlacHeader.Probe(header.Bytes, header.Length, out var wave)
                : WaveHeader.Probe(header.Bytes, header.Length, out wave, ct);
            return new(header.Length, Wave: wave, InvalidAudio: result == AudioProbeResult.Invalid);
        }
        if (address.InputName == "image") return new(header.Length, ImageHeader.Read(header.Bytes));

        var dimensions = VideoHeader.Read(header.Bytes, out long index);
        if (dimensions == default && index >= header.Bytes.Length && index < header.Length)
        {
            var tail = await storage.ReadHeaderAsync(address, owner, index, headerBytes, header.Version, ct);
            dimensions = VideoHeader.Movie(tail.Bytes, out _);
        }
        return new(header.Length, dimensions);
    }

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
