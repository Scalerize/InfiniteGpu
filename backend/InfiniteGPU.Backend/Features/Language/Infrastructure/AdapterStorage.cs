using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

internal sealed class AdapterStorage(TaskArtifactStorage storage)
{
    private sealed record Report(Output?[]? Outputs);
    private sealed record Output(string TensorName, string? FileUrl, string? Sha256, int Version, byte[]? LayerHashes);

    internal static bool NeedsSpool(AdapterRow[] shards, bool canonical = false) => canonical
        ? ReadOutput(shards[0].Results).LayerHashes == null : shards.Any(s => ReadOutput(s.Results).LayerHashes == null);

    internal TrainingCheckpointSource Resolve(ReservedMember member, AdapterRow[] shards) =>
        Resolve(member.Owner, member.ResumeFromTaskId ?? throw new InvalidDataException("This task has no checkpoint."),
            shards, member.Assignment).Source;

    internal (StageDefinition Stage, TrainingCheckpointSource Source) Resolve(string owner, Guid id, AdapterRow[] shards,
        WorkerAssignment? assignment = null)
    {
        if (shards.Length == 0) throw new InvalidDataException("Missing checkpoint.");
        var saved = ReadJob(shards[0], id, shards.Length);
        if (saved.TensorParallel)
        {
            saved.ValidatePurpose();
            if (!saved.Workload.TrainingOnly) throw new InvalidDataException("Expected a trained tensor adapter.");
        }
        var job = assignment?.Job ?? saved;
        var stage = assignment?.Definition ??
            new StageDefinition(job.Model.Config, job.Workload, new(0, job.Model.Config.NumHiddenLayers));
        var selected = stage.Layers;
        bool noFactors = job is { TensorParallel: true, Resume: true, Workload.AdapterRank: > 0 } &&
            AdapterLayout.Empty(job.Model.Config.Shape, selected);
        var parts = new List<CheckpointPart>();
        int? version = null;
        int position = 0;
        for (int i = 0; i < shards.Length; i++)
        {
            var shard = shards[i];
            var prior = i == 0 ? saved : ReadJob(shard, id, shards.Length);
            if (shard.Count != shards.Length || shard.Index != i || shard.LeaseId is not { } lease || lease == Guid.Empty ||
                prior.Model.Commit != job.Model.Commit || prior.Model.Repository != job.Model.Repository ||
                prior.Workload.AdapterRank != job.Workload.AdapterRank ||
                prior.Model.Config.NumHiddenLayers != job.Model.Config.NumHiddenLayers ||
                !prior.Layers.AsSpan().SequenceEqual(saved.Layers))
                throw new InvalidDataException("Incompatible checkpoint.");
            var range = prior.Layers[i];
            // Tensor ranks cover the same layers. Only the input rank publishes the
            // canonical rows, including those reduced from the attention followers.
            if (saved.TensorParallel && i != 0)
            {
                if (!prior.Workload.TrainingOnly || prior.Epochs != saved.Epochs || FindOutput(shard.Results) != null)
                    throw new InvalidDataException("Unexpected tensor checkpoint owner.");
                continue;
            }
            if (range.Start != position || range.Count <= 0 || range.Count > job.Model.Config.NumHiddenLayers - position)
                throw new InvalidDataException("Invalid checkpoint layer range.");
            position = range.End;
            if (range.End <= selected.Start || range.Start >= selected.End) continue;
            var output = ReadOutput(shard.Results);
            var address = new ArtifactAddress(id, shard.SubtaskId, TaskUploadFileType.Output, "adapter", "safetensors");
            if (output.Sha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) || output.Version < 1 ||
                version != null && output.Version != version || output.FileUrl != address.ToString())
                throw new InvalidDataException("Missing checkpoint, digest or version.");
            version = output.Version;
            var hashes = output.LayerHashes;
            if (hashes != null)
            {
                if (hashes.Length != (long)range.Count * SHA256.HashSizeInBytes)
                    throw new InvalidDataException("Invalid layer digests.");
                int start = Math.Max(range.Start, selected.Start);
                int count = Math.Min(range.End, selected.End) - start;
                if (count != range.Count)
                    hashes = hashes.AsSpan((start - range.Start) * SHA256.HashSizeInBytes, count * SHA256.HashSizeInBytes).ToArray();
            }
            // An FFN-only worker still authenticates the same version. Never issue
            // it a storage grant for another worker's query/value factors.
            if (noFactors) continue;
            parts.Add(new CheckpointPart(storage.Read(address, owner, lease).AbsoluteUri,
                digest, range.Start, range.Count) { LayerHashes = hashes });
        }
        if (version == null || !noFactors && parts.Count == 0 || position != job.Model.Config.NumHiddenLayers)
            throw new InvalidDataException("Incomplete checkpoint set.");
        return (stage, new TrainingCheckpointSource(version.Value, parts));
    }

    private static ClusterJob ReadJob(AdapterRow row, Guid taskId, int count)
    {
        var job = JsonSerializer.Deserialize<LanguageSpec>(row.Spec, LanguageStore.Json)?.Job;
        if (job?.TaskId != taskId || job.Model?.Config is not { NumHiddenLayers: > 0 } ||
            job.Workload is not { AdapterRank: > 0 } || job.Layers?.Length != count)
            throw new InvalidDataException("Invalid adapter task.");
        return job;
    }

    private static Output ReadOutput(string? report) =>
        FindOutput(report) ?? throw new InvalidDataException("Missing adapter checkpoint.");

    private static Output? FindOutput(string? report)
    {
        var outputs = JsonSerializer.Deserialize<Report>(report ?? "{}", LanguageStore.Json)?.Outputs;
        Output? adapter = null;
        foreach (var output in outputs ?? [])
        {
            if (output?.TensorName != "adapter") continue;
            if (adapter != null) throw new InvalidDataException("Duplicate adapter checkpoint.");
            adapter = output;
        }
        return adapter;
    }
}
