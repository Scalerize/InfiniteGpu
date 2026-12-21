using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

internal sealed class AdapterStorage(TaskArtifactStorage storage)
{
    internal TrainingCheckpointSource Resolve(ReservedMember member, AdapterRow[] shards)
    {
        var id = member.ResumeFromTaskId ?? throw new InvalidDataException("This task has no checkpoint.");
        var selected = member.Assignment.Definition.Layers;
        var parts = new List<CheckpointPart>();
        int? version = null;
        int position = 0;
        for (int i = 0; i < shards.Length; i++)
        {
            var shard = shards[i];
            var prior = JsonSerializer.Deserialize<LanguageSpec>(shard.Spec, LanguageStore.Json)
                ?? throw new InvalidDataException("Invalid adapter task.");
            if (shard.Count != shards.Length || shard.Index != i || shard.LeaseId == null ||
                prior.Job.Model.Commit != member.Assignment.Job.Model.Commit ||
                prior.Job.Model.Repository != member.Assignment.Job.Model.Repository ||
                prior.Job.Workload.AdapterRank != member.Assignment.Job.Workload.AdapterRank)
                throw new InvalidDataException("Incompatible checkpoint.");
            var range = prior.Job.Layers[i];
            if (range.Start != position) throw new InvalidDataException("Checkpoint layer gap.");
            position = range.End;
            if (range.End <= selected.Start || range.Start >= selected.End) continue;
            using var doc = JsonDocument.Parse(shard.Results ?? "{}");
            var output = doc.RootElement.GetProperty("outputs").EnumerateArray().Single(
                e => e.GetProperty("tensorName").GetString() == "adapter");
            var address = new ArtifactAddress(id, shard.SubtaskId, TaskUploadFileType.Output, "adapter", "safetensors");
            var digest = output.GetProperty("sha256").GetString();
            int snapshotVersion = output.GetProperty("version").GetInt32();
            if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit) || snapshotVersion < 1 ||
                version != null && snapshotVersion != version || output.GetProperty("fileUrl").GetString() != address.ToString())
                throw new InvalidDataException("Missing checkpoint, digest or version.");
            version = snapshotVersion;
            parts.Add(new CheckpointPart(storage.Read(address, member.Owner, shard.LeaseId).AbsoluteUri, digest, range.Start, range.Count));
        }
        if (parts.Count == 0 || position != member.Assignment.Job.Model.Config.NumHiddenLayers)
            throw new InvalidDataException("Incomplete checkpoint set.");
        return new(version!.Value, parts);
    }
}
