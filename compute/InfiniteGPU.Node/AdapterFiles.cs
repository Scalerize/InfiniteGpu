using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.Node;

internal static class AdapterFiles
{
    private sealed record FileEntry(string Name, LayerRange Layers, string Sha256);
    private sealed record Metadata(int Version, DecoderConfig Model, Workload Job, FileEntry[] Files, string? Origin);

    public static async Task<AdapterSnapshot> ReadAsync(string path, DecoderConfig model, Workload job,
        PipelinePlacement placement, long limit, string? origin, CancellationToken ct)
    {
        var root = Path.GetFullPath(path);
        var manifest = new FileInfo(Path.Combine(root, "manifest.json"));
        if (!manifest.Exists || manifest.Length is <= 0 or > 4194304)
            throw new InvalidDataException("Invalid checkpoint manifest.");
        var meta = JsonSerializer.Deserialize<Metadata>(await File.ReadAllBytesAsync(manifest.FullName, ct), NodeApplication.Protocol)
            ?? throw new InvalidDataException("Missing checkpoint metadata.");
        meta.Model.Validate();
        if (meta.Model.Shape != model.Shape || meta.Model.ModelType != model.ModelType || meta.Version < 0 ||
            meta.Job.AdapterRank != job.AdapterRank || meta.Files.Length is < 1 or > 256 ||
            meta.Origin != null && !string.Equals(meta.Origin, origin, StringComparison.Ordinal))
            throw new InvalidDataException("Checkpoint model or rank mismatch.");
        int cursor = 0;
        long total = 0;
        var shards = new List<byte[]>();
        for (int i = 0; i < meta.Files.Length; i++)
        {
            var file = meta.Files[i];
            file.Layers.Validate(model.NumHiddenLayers);
            if (file.Name != $"stage-{i:D4}.safetensors" || file.Layers.Start != cursor)
                throw new InvalidDataException("Non-contiguous checkpoint or invalid shard path.");
            cursor = file.Layers.End;
            var part = new FileInfo(Path.Combine(root, file.Name));
            if (!part.Exists || (part.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (total = checked(total + part.Length)) > limit / 3)
                throw new InvalidDataException("Missing or oversized checkpoint.");
            var payload = await File.ReadAllBytesAsync(part.FullName, ct);
            if (!string.Equals(file.Sha256, Convert.ToHexString(SHA256.HashData(payload)), StringComparison.Ordinal))
                throw new InvalidDataException("Checkpoint digest mismatch.");
            shards.Add(payload);
        }
        if (cursor != model.NumHiddenLayers) throw new InvalidDataException("Incomplete checkpoint.");
        return new(meta.Version, placement.Stages.Select(p =>
            AdapterArchive.Select(new StageDefinition(model, job, p.Layers), shards)).ToArray());
    }

    public static async Task SaveAsync(string path, DecoderConfig model, Workload job, PipelinePlacement placement,
        AdapterSnapshot checkpoint, CancellationToken ct, string? origin = null)
    {
        var root = Path.GetFullPath(path);
        if (Directory.Exists(root)) throw new IOException("A checkpoint with this name already exists.");
        var staging = root + "." + Guid.NewGuid().ToString("N") + ".partial";
        Directory.CreateDirectory(staging);
        var files = new List<object>();
        for (int i = 0; i < checkpoint.Stages.Count; i++)
        {
            var name = $"stage-{i:D4}.safetensors";
            var bytes = checkpoint.Stages[i];
            await File.WriteAllBytesAsync(Path.Combine(staging, name), bytes, ct);
            files.Add(new { name, placement.Stages[i].Layers, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
        }
        var manifest = new { checkpoint.Version, model, job, files, origin };
        await File.WriteAllBytesAsync(Path.Combine(staging, "manifest.json"),
            JsonSerializer.SerializeToUtf8Bytes(manifest, NodeApplication.Protocol), ct);
        Directory.Move(staging, root);
    }
}
