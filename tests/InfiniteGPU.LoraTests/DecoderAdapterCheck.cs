using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.LoraTests;

/// <summary>Replay NativeTests hybrid-lora-checks with independent isolated processes owning disjoint layers.</summary>
[SupportedOSPlatform("windows")]
internal static class DecoderAdapterCheck
{
    private sealed record Witness(DecoderConfig Config, Workload Workload, int[][] Inputs, StepReport Report,
        PredictedToken Token, double Rate);

    internal static async Task RunAsync(string folder, CancellationToken ct, bool planned, bool checkpoint, int pageRows)
    {
        int count = 0;
        foreach (var directory in Directory.EnumerateDirectories(folder).Prepend(folder))
        {
            string file = Path.Combine(directory, "adapter.json");
            if (!File.Exists(file)) continue;
            var witness = JsonSerializer.Deserialize<Witness>(File.ReadAllBytes(file))!;
            if (checkpoint)
                witness = witness with { Workload = witness.Workload with { CheckpointActivations = true } };
            if (pageRows > 0)
                witness = witness with { Workload = witness.Workload with { AttentionPageTokens = pageRows } };
            var expected = File.ReadAllBytes(Path.Combine(directory, "adapter.bin"));
            await CheckAsync(directory, witness, expected, ct, planned);
            count++;
        }
        if (count == 0) throw new InvalidDataException("Missing adapter reference.");
    }

    private static async Task CheckAsync(string directory, Witness witness, byte[] expected, CancellationToken ct, bool planned)
    {
        var config = witness.Config;
        int split = config.NumHiddenLayers / 2;
        var job = witness.Workload with { StreamWeights = true };
        var options = DecoderStorageFixture.Settings(job);
        StageDefinition[] stages = [new(config, job, new(0, split)),
            new(config, job, new(split, config.NumHiddenLayers - split))];
        var watch = Stopwatch.StartNew();
        var limits = stages.Select(stage => planned ? checked((int)((stage.PeakBytes + 1048575) >> 20)) :
            options.MemoryCeilingMiB).ToArray();
        Console.WriteLine($"{Path.GetFileName(directory)} planned {string.Join("/", stages.Select(s => s.PeakBytes >> 20))} MiB, " +
            $"limits {string.Join("/", limits)} MiB.");
        var isolated = await DecoderStorageFixture.OpenAsync(directory, options, stages, false, ct, planned);
        await using var pipeline = isolated.Pipeline;
        double setup = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        await pipeline.TrainBatchAsync(witness.Inputs, witness.Rate, 1e6, ct);
        if (job.AttentionPageTokens != 0)
        {
            watch.Stop();
            await EvaluateAsync(pipeline, ct);
            watch.Start();
        }
        var report = await pipeline.TrainBatchAsync(witness.Inputs, witness.Rate, 1e6, ct);
        double elapsed = watch.Elapsed.TotalMilliseconds;
        if (report.Version != witness.Report.Version || report.Examples != witness.Report.Examples ||
            Math.Abs(report.Loss - witness.Report.Loss) > 1e-4 ||
            Math.Abs(report.GradientNorm - witness.Report.GradientNorm) > .0005)
            throw new InvalidDataException($"Changed isolated training result: {report} vs {witness.Report}.");
        var snapshot = await pipeline.SnapshotAsync(ct);
        var error = AdapterWeights.Compare(AdapterWeights.Read(new(report.Version, [expected])),
            AdapterWeights.Read(snapshot), 1e-5);
        var parts = stages.Select(stage => AdapterArchive.Select(stage, [expected])).ToArray();
        await pipeline.RestoreAsync(new(report.Version, parts), ct);
        var result = await EvaluateAsync(pipeline, ct);
        if (result.Id != witness.Token.Id || Math.Abs(result.Score - witness.Token.Score) > .0001)
            throw new InvalidDataException("Wrong prediction after restoring a repartitioned checkpoint.");
        Console.WriteLine($"PASS {Path.GetFileName(directory)}, 2 AppContainers, 2 updates, Δweights {error:E2}, " +
            $"page {job.AttentionPageTokens}, startup {setup:F0} ms, train {elapsed:F0} ms, " +
            $"peak {string.Join("/", isolated.Sessions.Select(x => x.PeakBytes >> 20))} MiB");
    }

    private static async Task<PredictedToken> EvaluateAsync(DecoderPipeline pipeline, CancellationToken ct)
    {
        await foreach (var token in pipeline.GenerateAsync([1, 6, 7, 8], 1, ct))
            if (double.IsFinite(token.Score)) return token;
        throw new InvalidDataException("Evaluation did not produce a finite token score.");
    }
}
