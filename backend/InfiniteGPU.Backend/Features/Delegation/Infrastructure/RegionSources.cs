using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Delegation.Infrastructure;

// Server-only metadata. Do not copy a source URL or a storage ticket into another job.
// The name hash keeps arbitrary tensor names out of the URI authorization predicate.
internal sealed record RegionFile(string NameHash, string Digest, long Bytes, string? Version)
{
    internal static string Name(ArtifactAddress key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.InputName)));

    internal static string? VersionOf(TaskArtifactStorage.Source file, DateTimeOffset expires) =>
        file.Package == null && file.ETag is { Length: > 0 and <= 128 } tag &&
        (file.Expires == null || file.Expires >= expires) ? tag : null;

    internal async Task<TaskArtifactStorage.Source> VerifyAsync(TaskArtifactStorage storage,
        ArtifactAddress physical, string owner, DateTimeOffset expires, CancellationToken ct, Guid? producingLease = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Version == null || expires <= DateTimeOffset.UtcNow) throw RegionSources.Unavailable();
        TaskArtifactStorage.Source file;
        try
        {
            file = producingLease is { } lease
                ? await storage.ConfirmVersionAsync(physical, owner, lease, Bytes, ct)
                : await storage.DescribeAsync(physical, owner, ct);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or Azure.RequestFailedException { Status: 404 })
        { throw RegionSources.Unavailable(); }
        if (file.Bytes != Bytes || VersionOf(file, expires) != Version) throw RegionSources.Unavailable();
        return file;
    }
}

internal sealed partial record RegionSources(Guid TaskId, Guid SubtaskId, Guid Scope, DateTimeOffset Expires,
    RegionFile[] Files, RegionSourceReuse? Reuse, Guid? PreviousSubtask)
{
    private sealed record Spec(RegionSources? RegionSources);
    internal static AdmissionException Unavailable() => new(412, RegionSourceReuse.Unavailable);

    internal static RegionSources? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > 2 << 20) return null;
        try
        {
            var value = JsonSerializer.Deserialize<Spec>(json, JsonSerializerOptions.Web)?.RegionSources;
            if (value is not { Files.Length: >= 1 and <= RegionSourceDigests.MaximumSourceFiles } || value.TaskId == Guid.Empty ||
                value.SubtaskId == Guid.Empty || value.Files.Any(f => f == null) ||
                value.Published is { Length: > RegionSourceDigests.MaximumPorts } || value.Published?.Any(f => f == null) == true ||
                value.Reuse is { } reuse && (!reuse.Valid(value.Files.Length - 1) ||
                    reuse.Outputs != null && (value.ProducingSubtask is not Guid producer || producer == Guid.Empty) ||
                    reuse.PreviousTaskId == value.TaskId || value.PreviousSubtask is not Guid old || old == Guid.Empty))
                return null;
            return value;
        }
        catch (JsonException) { return null; }
    }

    internal async Task<Uri?> ReadAsync(AppDbContext db, TaskArtifactStorage storage, ArtifactAddress key, string owner,
        CancellationToken ct)
    {
        if (Reuse == null || key.TaskId != TaskId || key.SubtaskId != SubtaskId)
            throw new UnauthorizedAccessException();
        string name = RegionFile.Name(key);
        int index = key switch
        {
            { FileType: TaskUploadFileType.Model, FileExtension: "onnx", InputName: "model" } => 0,
            { FileType: TaskUploadFileType.Input, FileExtension: "npy" } =>
                Array.FindIndex(Files, 1, f => f.NameHash == name),
            _ => -1
        };
        if (index < 0 || !Reuse.Includes(index)) return null;
        if (Reuse.OutputFor(index) is { } output)
            return await ReadOutputAsync(db, storage, output, Files[index], owner, ct);
        if (Files[index].NameHash != name) throw new UnauthorizedAccessException();
        var physical = key with { TaskId = Reuse.PreviousTaskId, SubtaskId = PreviousSubtask!.Value };
        try { await Files[index].VerifyAsync(storage, physical, owner, Expires, ct); }
        catch (AdmissionException) { throw new UnauthorizedAccessException(); }
        return storage.Read(physical, owner, null, Expires);
    }
}

internal sealed partial record RegionGrant
{
    private sealed record PreviousWork(string Spec, Guid SubtaskId);
    private static readonly Func<AppDbContext, Guid, Guid, string, RunTarget, int, CancellationToken, Task<PreviousWork?>> Prior =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, Guid taskId, string owner, RunTarget target, int sequence,
            CancellationToken ct) =>
            (from session in db.RegionSessions.TagWith("Regions.Sources")
             join job in db.Tasks on session.LastTaskId equals (Guid?)job.Id
             join work in db.Subtasks on job.Id equals work.TaskId
             where session.Id == id && session.UserId == owner && session.Target == target &&
                session.ClosedAtUtc == null && session.ExpiresAtUtc > DateTime.UtcNow && session.Sequence == sequence &&
                job.Id == taskId && job.UserId == owner && job.User.IsActive && job.Status == State.Completed &&
                job.RegionExpiresAtUtc == session.ExpiresAtUtc && work.Status == SubtaskStatus.Completed &&
                !db.ReviewRequests.Any(r => r.UserId == owner && r.Kind == ReviewKind.AccountDeletion &&
                    r.ApprovedAtUtc != null && r.ResolvedAtUtc == null)
             select new PreviousWork(work.ExecutionSpecJson, work.Id)).SingleOrDefault());

    private RegionSources? _previous;
    internal RegionSources? Sources { get; private set; }
    private DateTimeOffset Expires => new(DateTime.SpecifyKind(Session.ExpiresAtUtc, DateTimeKind.Utc));
    private Guid Scope => RegionSourceDigests.ScopeFor(Session.Id, Workload!.Phase);

    internal async Task FindSourcesAsync(AppDbContext db, string owner, RunTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Workload is not { Reuse: { } reuse, Sources: { } hashes } || !reuse.Valid(hashes.Inputs.Length) ||
            owner != Session.UserId || target != Session.Target || Session.LastTaskId != reuse.PreviousTaskId)
            throw RegionSources.Unavailable();
        var prior = await Prior(db, Session.Id, reuse.PreviousTaskId, owner, target, Sequence - 1, ct);
        var source = RegionSources.Parse(prior?.Spec);
        if (source == null || prior == null || source.TaskId != reuse.PreviousTaskId || source.Scope != Scope ||
            source.Expires != Expires || source.Expires <= DateTimeOffset.UtcNow)
            throw RegionSources.Unavailable();
        if (reuse.Outputs != null)
            await BindOutputsAsync(db, owner, source, prior.SubtaskId, reuse.Outputs, ct);
        _previous = source;
    }

    private string Digest(int index) => index == 0 ? Workload!.Sources!.Graph : Workload!.Sources!.Inputs[index - 1];

    internal async Task<TaskArtifactStorage.Source> PreviousSourceAsync(TaskArtifactStorage storage,
        ArtifactAddress key, int index, string owner, CancellationToken ct)
    {
        if (_previous != null && owner == Session.UserId && _outputs != null &&
            _outputs.TryGetValue(index, out var output) && key is { FileType: TaskUploadFileType.Input, FileExtension: "npy" })
            return await output.File.VerifyAsync(storage, output.Address, owner, Expires, ct, _producingLease);
        if (_previous == null || owner != Session.UserId || index >= _previous.Files.Length ||
            _previous.Reuse?.Includes(index) == true || Workload?.Reuse?.Includes(index) != true ||
            _previous.Files[index].NameHash != RegionFile.Name(key) || _previous.Files[index].Digest != Digest(index))
            throw RegionSources.Unavailable();
        var physical = key with { TaskId = _previous.TaskId, SubtaskId = _previous.SubtaskId };
        return await _previous.Files[index].VerifyAsync(storage, physical, owner, Expires, ct);
    }

    internal void CaptureSources(ArtifactAddress[] keys, TaskArtifactStorage.Source[] values)
    {
        if (Workload?.Sources == null) return;
        if (!Workload.Sources.Valid(keys.Length - 1)) throw new AdmissionException(422, "Invalid source count.");
        var files = new RegionFile[keys.Length];
        for (int index = 0; index < keys.Length; index++)
        {
            var key = keys[index];
            if (key.TaskId != keys[0].TaskId || key.SubtaskId != keys[0].SubtaskId ||
                (index == 0 ? key is not { FileType: TaskUploadFileType.Model, InputName: "model", FileExtension: "onnx" }
                    : key is not { FileType: TaskUploadFileType.Input, FileExtension: "npy" }))
                throw new AdmissionException(422, "Invalid source identity.");
            files[index] = new(RegionFile.Name(key), Digest(index), values[index].Bytes,
                RegionFile.VersionOf(values[index], Expires));
        }
        Sources = new(keys[0].TaskId, keys[0].SubtaskId, Scope, Expires, files, Workload.Reuse, _previous?.SubtaskId)
            { ProducingSubtask = _producingSubtask };
    }
}
