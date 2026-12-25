using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Node;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    private static async Task VerifyLocalAdapterAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(true);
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
            const string origin = "fixture";
            Task Save(CancellationToken token) => AdapterFiles.SaveAsync(path, model.Config,
                source.Stages[0].Definition.Workload, source.Stages, training.Version, origin, token);
            Task<int> Restore(string revision) => AdapterFiles.RestoreAsync(path, model.Config,
                target.Stages[0].Definition.Workload, target.Stages, 8192, revision, ct);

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
            await RejectAsync<InvalidDataException>(() => Restore("different-source"));
            var last = Directory.EnumerateFiles(path, "*.safetensors").Order(StringComparer.Ordinal).Last();
            var data = await File.ReadAllBytesAsync(last, ct);
            data[^1] ^= 1;
            await File.WriteAllBytesAsync(last, data, ct);
            await RejectAsync<InvalidDataException>(() => Restore(origin));
            Require(restored == 0);

            data[^1] ^= 1;
            await File.WriteAllBytesAsync(last, data, ct);
            var version = await Restore(origin);
            Require(restored == target.Stages.Length && version == training.Version);
            var snapshot = new DecoderRequest(DecoderOp.Snapshot, Guid.NewGuid(), Version: version);
            var replies = await Task.WhenAll(target.Stages.Select(s => s.RunAsync(snapshot, ct).AsTask()));
            AdapterWeights.Compare(expected,
                AdapterWeights.Read(new(version, replies.Select(r => r.Checkpoint!).ToArray())), 0);
            Console.WriteLine("Local LoRA archive: two shards restored on three stages, identical weights.");
        }
        finally { directory.Delete(recursive: true); }
    }
}
