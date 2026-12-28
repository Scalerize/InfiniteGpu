using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Separate source resolution from generation. An immutable Hub source can
/// reuse its verified capture without downloading a second copy of the training checkpoint.</summary>
internal sealed class TrainingMaterial
{
    internal required string Digest { get; init; }
    internal required byte[] Options { get; init; }
    internal HubTrainingSource? Hub { get; init; }
    internal ModuleCheckpoint? Checkpoint { get; init; }
    internal FrozenMaterial? Frozen { get; init; }
    internal LocalModuleBundle? Module { get; init; }
    internal LocalModuleApproval? Approval =>
        Module == null ? null : new(Convert.FromHexString(Module.SourceSha256));
    private IReadOnlyDictionary<string, byte[]>? _files;
    internal byte[]? OnnxGraph => Hub == null && Module == null && Frozen == null &&
        _files?.TryGetValue("model.onnx", out var graph) == true ? graph : null;

    internal static async Task<TrainingMaterial> ReadAsync(HubClient? client, string? path,
        TrainingImport request, long limit, CancellationToken ct)
    {
        if (request.Local)
        {
            // The picker and review dialog supply the files. A subsequent submission may
            // only reuse this exact preparation. It never silently re-executes model.py.
            if (request.Hub != null || path != null ||
                (request.SubtaskId == null || request.Checkpoint == null) && request.Objective is not { Kind: "loss", Target: null } ||
                request.SubtaskId == null && request.ApprovedProgram is not { PreparesTraining: true } ||
                request.SubtaskId != null && (request.ApprovedProgram != null ||
                    request.SourceSha256 is not { Length: 64 } approvedHash || !approvedHash.All(char.IsAsciiHexDigit)))
                throw Changed();
            if (request.Checkpoint is { } selected)
                return await selected.PrepareAsync(client ?? throw Changed(), request.ApprovedProgram, request.SourceSha256,
                    request.ExternalBytes, ct).ConfigureAwait(false);
            if (request.ApprovedProgram?.RequiresCheckpoint == true) throw Changed();
            return new()
            {
                Module = request.ApprovedProgram, Options = "module/sgd/1"u8.ToArray(),
                Digest = request.ApprovedProgram?.Identity() ?? request.SourceSha256!
            };
        }
        if (request.Hub is { } source)
        {
            if (client == null || !HubLocation.Valid(source.Model)) throw new InvalidDataException("Invalid Hub model.");
            if (request.SubtaskId != null)
            {
                if (request.SourceSha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) ||
                    !HubRevision.ValidCommit(source.Revision)) throw Changed();
                return new() { Hub = source, Options = source.Request(request.Objective), Digest = digest };
            }
            if (string.IsNullOrEmpty(source.Revision))
            {
                string pin = await client.PinComponentAsync(source.Model, ct).ConfigureAwait(false);
                source = source with { Revision = pin[^40..] };
            }
            _ = source.Request(request.Objective);
            var maximum = request.ExternalBytes;
            if (source.Frozen != null && maximum <= 0)
                throw new InvalidDataException("A staged model limit is required.");
            var snapshot = await (source.BaseModel is { } basis
                ? client.SnapshotWithAdapterAsync(source.Model, source.Revision!, basis, source.AdapterScale, maximum, ct)
                : client.SnapshotAsync(source.Model, source.Revision!, Math.Max(limit, maximum), ct,
                    includeLibraryIndex: source.Call != null)).ConfigureAwait(false);
            if (snapshot.IsPipeline || (snapshot.Library != "transformers" || snapshot.Component != null) &&
                (source.Call == null || source.Frozen != "explicit"))
                throw new NotSupportedException("Choose a model with a supervised task.");
            // Resolve every shard before fetching values. Large bases automatically use the
            // metadata-only first pass. Their full payload is never requested during preparation.
            if (source.Frozen == null && (snapshot.Shards.Sum(s => s.Bytes) > limit ||
                    snapshot.Shards.Sum(s => s.SourceBytes) > limit))
            {
                if (maximum <= 0) throw new InvalidDataException("No external model capacity available.");
                source = source with { Frozen = "automatic" };
            }
            if (source.Frozen != null)
            {
                if (source.BaseModel != null)
                    source = source with { BaseModel = source.BaseModel.Split('@')[0] + "@" + snapshot.Revision };
                return new()
                {
                    Hub = source, Options = source.Request(request.Objective), Digest = snapshot.Fingerprint(),
                    Frozen = new(snapshot, source.Request(request.Objective, snapshot), maximum,
                        Parameters: source.Frozen == "explicit" ? request.Objective.Parameters : null)
                };
            }
            var options = source.Request(request.Objective);
            var contents = await client.ReadTrainingWeightsAsync(snapshot, limit, ct).ConfigureAwait(false);
            return new() { Hub = source, Options = options, Digest = SnapshotIdentity.Complete(contents), _files = contents };
        }

        await using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length <= 0 || stream.Length > limit) throw new InvalidDataException("Model exceeds the capture limit.");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (request.SubtaskId.HasValue && hash != request.SourceSha256) throw Changed();
        return new()
        {
            Digest = hash, Options = request.Objective.Request(bytes, ct),
            _files = new Dictionary<string, byte[]> { ["model.onnx"] = bytes }
        };
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> LoadAsync(
        HubClient client, HubTrainingSource hub, long limit, CancellationToken ct)
    {
        var snapshot = await client.SnapshotAsync(hub.Model, hub.Revision!, limit, ct).ConfigureAwait(false);
        if (snapshot.Library != "transformers") throw new NotSupportedException("Choose a model with a prediction head.");
        return await client.ReadTrainingWeightsAsync(snapshot, limit, ct).ConfigureAwait(false);
    }

    internal async Task MaterializeAsync(HubClient? client, long limit, CancellationToken ct)
    {
        if (_files != null || Module != null || Frozen != null) return;
        if (client == null || Hub == null || Hub.Frozen != null) throw Changed();
        var contents = await LoadAsync(client, Hub, limit, ct).ConfigureAwait(false);
        if (SnapshotIdentity.Complete(contents) != Digest) throw Changed();
        _files = contents;
    }

    internal void Write(string folder, CancellationToken ct)
    {
        if (Module != null)
        {
            Module.Stage(folder, ct);
            return;
        }
        var directory = Hub == null ? folder : Directory.CreateDirectory(Path.Combine(folder, "snapshot")).FullName;
        foreach (var (name, data) in _files ?? throw Changed())
        {
            ct.ThrowIfCancellationRequested();
            File.WriteAllBytes(Path.Combine(directory, name), data);
        }
        File.WriteAllBytes(Path.Combine(folder, "request.json"), Options);
    }

    private static InvalidDataException Changed() => new("The selected model changed. Review it again.");
}
