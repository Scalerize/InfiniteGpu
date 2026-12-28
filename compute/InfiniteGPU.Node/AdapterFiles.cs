using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.Node;

/// <summary>Local command checkpoints. The model fixes the file sizes and layer ranges.
/// Verify all files before modifying the first stage, then restore one stage at a time.</summary>
internal static class AdapterFiles
{
    private sealed record FileEntry(string Name, LayerRange Layers, string Sha256);
    private sealed record Metadata(int Version, DecoderConfig Model, Workload Job, FileEntry[] Files,
        string? Origin, string BaseSha256);

    public static async Task<int> RestoreAsync(string path, DecoderConfig model, Workload job,
        IReadOnlyList<IDecoderStage> stages, long memory, string? origin, string baseSha256, CancellationToken ct)
    {
        if (job.Training)
            foreach (var stage in stages) stage.TrainingProfile.Require(DecoderOp.Restore);
        var root = Path.GetFullPath(path);
        var manifest = new FileInfo(Path.Combine(root, "manifest.json"));
        if (!manifest.Exists || manifest.Length <= 0 || manifest.Length > memory ||
            (manifest.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid checkpoint manifest.");
        await using var metadata = manifest.OpenRead();
        var meta = await JsonSerializer.DeserializeAsync<Metadata>(metadata, NodeApplication.Protocol, ct);
        if (meta is not { Model: not null, Job: not null, Files.Length: > 0 } ||
            meta.Files.Length > model.NumHiddenLayers || meta.Version < 0 ||
            meta.Job.AdapterRank != job.AdapterRank || job.AdapterRank < 1 ||
            !WeightDescriptor.ValidKey(baseSha256) || meta.BaseSha256 != baseSha256 ||
            !string.Equals(meta.Origin, origin, StringComparison.Ordinal))
            throw new InvalidDataException("Checkpoint model or rank mismatch.");
        meta.Model.Validate();
        if (meta.Model.Shape != model.Shape || meta.Model.ModelType != model.ModelType)
            throw new InvalidDataException("Checkpoint model mismatch.");

        var sources = new List<AdapterArchive.FilePart>(meta.Files.Length);
        try
        {
            int cursor = 0;
            for (int i = 0; i < meta.Files.Length; i++)
            {
                var file = meta.Files[i];
                if (file == null || file.Name != Name(i) || file.Layers.Start != cursor)
                    throw new InvalidDataException("Non-contiguous checkpoint or invalid shard path.");
                file.Layers.Validate(model.NumHiddenLayers);
                cursor = file.Layers.End;
                sources.Add(await AdapterArchive.FilePart.OpenAsync(Path.Combine(root, file.Name),
                    new(model, job, file.Layers), file.Sha256, ct));
            }
            if (cursor != model.NumHiddenLayers) throw new InvalidDataException("Incomplete checkpoint.");
            var session = Guid.NewGuid();
            foreach (var stage in stages)
            {
                if (stage is IAdapterChannel channel)
                {
                    await channel.RestoreAsync(meta.Version, (stream, token) =>
                        AdapterArchive.SelectToAsync(stage.Definition, sources, stream, token), ct);
                }
                else
                {
                    // The loopback RPC benchmark still accepts a single contiguous frame per stage.
                    var bytes = new AdapterCheckpoint(stage.Definition).Allocate(out _);
                    using var target = new MemoryStream(bytes);
                    await AdapterArchive.SelectToAsync(stage.Definition, sources, target, ct);
                    await stage.RunAsync(new(DecoderOp.Restore, session, Version: meta.Version, Checkpoint: bytes), ct);
                }
            }
            return meta.Version;
        }
        finally
        {
            foreach (var source in sources) await source.DisposeAsync();
        }
    }

    public static async Task SaveAsync(string path, DecoderConfig model, Workload job,
        IReadOnlyList<IDecoderStage> stages, int version, string? origin, string baseSha256, CancellationToken ct)
    {
        if (!job.Training || stages.Count == 0 || !WeightDescriptor.ValidKey(baseSha256))
            throw new InvalidDataException("A verified decoder base is required to save an adapter.");
        foreach (var stage in stages) stage.TrainingProfile.Require(DecoderOp.Snapshot);
        var root = Path.GetFullPath(path);
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("A checkpoint with this name already exists.");
        var staging = root + "." + Guid.NewGuid().ToString("N") + ".partial";
        Directory.CreateDirectory(staging);
        var files = new List<FileEntry>(stages.Count);
        try
        {
            var session = Guid.NewGuid();
            for (int i = 0; i < stages.Count; i++)
            {
                var stage = stages[i];
                string name = Name(i);
                await using var output = new FileStream(Path.Combine(staging, name), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                string sha;
                if (stage is IAdapterChannel channel)
                    sha = (await channel.SaveAsync(version, output, ct)).Sha256;
                else
                {
                    var reply = await stage.RunAsync(new(DecoderOp.Snapshot, session, Version: version), ct);
                    if (reply.Checkpoint is not { Length: > 0 } bytes || reply.Version != version)
                        throw new InvalidDataException("Incomplete local adapter.");
                    await output.WriteAsync(bytes, ct);
                    sha = Convert.ToHexString(SHA256.HashData(bytes));
                }
                files.Add(new(name, stage.Definition.Layers, sha));
            }
            var manifest = new Metadata(version, model, job, files.ToArray(), origin, baseSha256);
            await using (var output = File.Create(Path.Combine(staging, "manifest.json")))
                await JsonSerializer.SerializeAsync(output, manifest, NodeApplication.Protocol, ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, root);
        }
        catch
        {
            // The unique directory contains only files created above. Never remove the destination.
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            throw;
        }
    }

    private static string Name(int index) => FormattableString.Invariant($"stage-{index:D4}.safetensors");
}
