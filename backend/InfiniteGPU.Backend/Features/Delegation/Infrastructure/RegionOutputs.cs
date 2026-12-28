using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using Microsoft.EntityFrameworkCore;
using ReviewKind = InfiniteGPU.Backend.Data.Entities.ReviewKind;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Delegation.Infrastructure;

internal sealed partial record RegionSources
{
    public RegionFile[]? Published { get; init; }
    public Guid? ProducingSubtask { get; init; }

    // The provider uploads create-only NPY files. Their size, version and optional
    // expiry are confirmed by the storage adapter, never accepted from the worker.
    private static bool Confirmed(ProviderArtifact file, Guid task, DateTimeOffset expires) =>
        file.Address.TaskId == task && file.Address is { FileType: TaskUploadFileType.Output, FileExtension: "npy" } &&
        file.ExpectedBytes is > 0 and <= int.MaxValue &&
        file.VerifiedVersion is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(file.VerifiedVersion) &&
        (file.VerifiedExpiry == null || file.VerifiedExpiry >= expires);

    internal static bool VerifiedPhase(ProviderArtifact[] files, Guid task, Guid attempt, DateTime expires)
    {
        var deadline = new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc));
        return files.Length is > 0 and <= RegionSourceDigests.MaximumPorts &&
            files.All(file => file.Address.SubtaskId == attempt && Confirmed(file, task, deadline));
    }

    // This metadata is committed under the same row-version guard as the result.
    // Neither the provider nor a later request can supply the ETag or size.
    internal static string? Publish(string spec, string result, ProviderArtifact[] files)
    {
        var source = Parse(spec);
        if (source == null || source.Reuse?.Outputs != null ||
            files.Length is < 1 or > RegionSourceDigests.MaximumPorts) return null;
        using var document = JsonDocument.Parse(result);
        var outputs = document.RootElement.GetProperty("outputs");
        if (outputs.GetArrayLength() != files.Length) return null;
        var published = new RegionFile[files.Length];
        for (int i = 0; i < files.Length; i++)
        {
            var file = files[i];
            if (!Confirmed(file, source.TaskId, source.Expires) ||
                !outputs[i].TryGetProperty("sha256", out var sha) ||
                sha.GetString() is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit))
                return null;
            published[i] = new(RegionFile.Name(file.Address),
                RegionSourceDigests.FromSha256(source.Scope, Convert.FromHexString(digest)),
                file.ExpectedBytes!.Value, file.VerifiedVersion!);
        }
        var value = JsonNode.Parse(spec)!.AsObject();
        value["regionSources"] = JsonSerializer.SerializeToNode(source with { Published = published }, JsonSerializerOptions.Web);
        var updated = value.ToJsonString();
        return updated.Length <= 2 << 20 ? updated : null;
    }

    // Resolve only the accepted physical producer. A retry can have a different
    // subtask from the original source paths. Never persist its private lease ID.
    internal static readonly Func<AppDbContext, string, Guid, Guid, DateTime, CancellationToken, Task<Guid?>> Producer =
        EF.CompileAsyncQuery((AppDbContext db, string owner, Guid task, Guid work, DateTime expiry, CancellationToken ct) =>
            db.ExecutionLeases.TagWith("Regions.OutputLease")
                .Where(l => l.SubtaskId == work && l.Subtask.TaskId == task && l.Subtask.Task.UserId == owner &&
                    l.Subtask.Task.User.IsActive && l.Subtask.Task.Status == State.Completed &&
                    l.Subtask.Task.RegionExpiresAtUtc == expiry && l.Subtask.Task.RegionExpiresAtUtc > DateTime.UtcNow &&
                    l.Subtask.Status == SubtaskStatus.Completed && l.Subtask.DeviceId == l.DeviceId &&
                    l.Subtask.AssignedProviderId == l.ProviderUserId && l.ReleasedAtUtc != null &&
                    !db.ReviewRequests.Any(r => r.UserId == owner && r.Kind == ReviewKind.AccountDeletion &&
                        r.ApprovedAtUtc != null && r.ResolvedAtUtc == null))
                .OrderByDescending(l => l.AcquiredAtUtc).ThenByDescending(l => l.ReleasedAtUtc).ThenByDescending(l => l.Id)
                .Select(l => (Guid?)l.Id).FirstOrDefault());

    private async Task<Uri> ReadOutputAsync(AppDbContext db, TaskArtifactStorage storage,
        string output, RegionFile file, string owner, CancellationToken ct)
    {
        if (Reuse == null || ProducingSubtask is not { } sub || Expires <= DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException();
        var lease = await Producer(db, owner, Reuse.PreviousTaskId, sub, Expires.UtcDateTime, ct)
            ?? throw new UnauthorizedAccessException();
        var physical = new ArtifactAddress(Reuse.PreviousTaskId, sub, TaskUploadFileType.Output, output, "npy");
        try { await file.VerifyAsync(storage, physical, owner, Expires, ct, lease); }
        catch (AdmissionException) { throw new UnauthorizedAccessException(); }
        return storage.Read(physical, owner, lease, Expires);
    }
}

internal sealed partial record RegionGrant
{
    private Dictionary<int, (ArtifactAddress Address, RegionFile File)>? _outputs;
    private Guid? _producingSubtask, _producingLease;

    private async Task BindOutputsAsync(AppDbContext db, string owner, RegionSources source, Guid work,
        RegionOutputReference[] outputs, CancellationToken ct)
    {
        if (source.Reuse?.Outputs != null || source.Published == null || work == Guid.Empty)
            throw RegionSources.Unavailable();
        var selected = new Dictionary<int, (ArtifactAddress, RegionFile)>(outputs.Length);
        foreach (var binding in outputs)
        {
            var key = new ArtifactAddress(source.TaskId, work, TaskUploadFileType.Output, binding.Output, "npy");
            string name = RegionFile.Name(key);
            int position = binding.Input + 1;
            var file = Array.Find(source.Published, item => item.NameHash == name);
            if (file == null || file.Version == null || file.Digest != Digest(position) || file.Bytes is <= 0 or > int.MaxValue)
                throw RegionSources.Unavailable();
            selected.Add(position, (key, file));
        }
        _producingLease = await RegionSources.Producer(db, owner, source.TaskId, work, Expires.UtcDateTime, ct)
            ?? throw RegionSources.Unavailable();
        _producingSubtask = work;
        _outputs = selected;
    }
}
