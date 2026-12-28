using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Node;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    private static async Task VerifyLocalAdapterAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(true);
        string original = model.Fingerprint();
        string hash = (await WeightCatalog.BuildAsync(model, model.Config.Shape, ct)).BaseSha256();
        var source = model.Open(2, 1, true);
        await using var training = source.Pipeline;
        await training.TrainStepAsync([1, 2, 3], Rate, 1, ct);
        var expected = AdapterWeights.Read(await training.SnapshotAsync(ct));
        var target = model.Open(3, 1, true, stream: true);
        await using var destination = target.Pipeline;
        var directory = Directory.CreateTempSubdirectory("infinitegpu-adapter-");
        try
        {
            string path = Path.Combine(directory.FullName, "checkpoint");
            Task Save(CancellationToken token) => AdapterFiles.SaveAsync(path, model.Config,
                source.Stages[0].Definition.Workload, source.Stages, training.Version, "fixture", hash, token);
            Task<int> Restore(string fingerprint, string? revision = "fixture") => AdapterFiles.RestoreAsync(path, model.Config,
                target.Stages[0].Definition.Workload, target.Stages, 8192, revision, fingerprint, ct);

            await RejectAsync<OperationCanceledException>(() => Save(new CancellationToken(true)));
            Require(!directory.EnumerateFileSystemInfos().Any());
            await Save(ct);
            await RejectAsync<IOException>(() => Save(ct));

            int restored = 0;
            foreach (var stage in target.Stages)
                stage.Before = (request, _) =>
                {
                    if (request.Op == DecoderOp.Restore) Interlocked.Increment(ref restored);
                    return Task.CompletedTask;
                };
            string different = (hash[0] == '0' ? "1" : "0") + hash[1..];
            await RejectAsync<InvalidDataException>(() => Restore(different));
            await RejectAsync<InvalidDataException>(() => Restore(hash, "different-source"));
            var manifest = Path.Combine(path, "manifest.json");
            var bytes = await File.ReadAllBytesAsync(manifest, ct);
            var edited = System.Text.Json.Nodes.JsonNode.Parse(bytes)!.AsObject();
            Require(edited.Remove("baseSha256"));
            await File.WriteAllTextAsync(manifest, edited.ToJsonString(), ct);
            await RejectAsync<InvalidDataException>(() => Restore(hash));
            await File.WriteAllBytesAsync(manifest, bytes, ct);
            var last = Directory.EnumerateFiles(path, "*.safetensors").Order(StringComparer.Ordinal).Last();
            var data = await File.ReadAllBytesAsync(last, ct);
            data[^1] ^= 1;
            await File.WriteAllBytesAsync(last, data, ct);
            await RejectAsync<InvalidDataException>(() => Restore(hash));
            Require(restored == 0);

            data[^1] ^= 1;
            await File.WriteAllBytesAsync(last, data, ct);
            var version = await Restore(hash);
            Require(restored == target.Stages.Length && version == training.Version);
            var snapshot = new DecoderRequest(DecoderOp.Snapshot, Guid.NewGuid(), Version: version);
            var replies = await Task.WhenAll(target.Stages.Select(s => s.RunAsync(snapshot, ct).AsTask()));
            AdapterWeights.Compare(expected,
                AdapterWeights.Read(new(version, replies.Select(r => r.Checkpoint!).ToArray())), 0);
            Require(model.Fingerprint() == original &&
                (await WeightCatalog.BuildAsync(model, model.Config.Shape, ct)).BaseSha256() == hash);
            Console.WriteLine("PASS LoRA frozen base, foreign fingerprint and modified payload refused before restore, 2 shards restored on 3 stages.");
        }
        finally { directory.Delete(recursive: true); }
    }
}
