using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.KernelTests;

/// <summary>Exercise ordinary stage requests including a remote tied head, mixed precision and a large finite gradient.</summary>
internal static class KernelChecks
{
    private const int Budget = 1024 * 1024 * 1024;

    public static async Task EnduranceAsync(string directory, CancellationToken ct)
    {
        var config = DecoderConfig.Read(directory) with { NumHiddenLayers = 2, EosTokenId = null };
        var job = new Workload(64, 64, AdapterRank: 4);
        var definition = new StageDefinition(config, job, new LayerRange(0, 2));
        var weights = new SafeTensorArchive(directory);
        await using var pipeline = new DecoderPipeline([new DecoderStage(definition, weights, Budget, ct: ct)]);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        long idleTensors = TorchSharp.torch.Tensor.TotalCount;
        int[][] rows = [[3, 5, 942, 2, 17, 200, 36, 321], [8, 92, 63, 512, 291, 80]];
        long baseline = 0;
        for (int version = 1; version <= 64; version++)
        {
            var report = await pipeline.TrainBatchAsync(rows, .03, .1, ct);
            if (report.Version != version || report.Examples != 12 || !double.IsFinite(report.Loss) ||
                !(report.GradientNorm > 0) || !double.IsFinite(report.GradientNorm))
                throw new ArithmeticException("Invalid training state after repeated updates.");
            if (version % 8 != 0) continue;
            var checkpoint = await pipeline.SnapshotAsync(ct);
            var prediction = await PredictAsync();
            await pipeline.RestoreAsync(checkpoint, ct);
            if (await PredictAsync() != prediction) throw new ArithmeticException("Restore changed the prediction.");
            process.Refresh();
            long resident = process.WorkingSet64;
            long committed = process.PrivateMemorySize64;
            if (version == 16) baseline = committed;
            if (version > 16 && committed - baseline > 64L * 1024 * 1024)
                throw new InvalidOperationException("Excessive retained memory after warmup.");
            long live = TorchSharp.torch.Tensor.TotalCount;
            if (live != idleTensors) throw new InvalidOperationException("A completed update retained a tensor.");
            Console.WriteLine(JsonSerializer.Serialize(new { report, resident, committed, prediction, live }));
        }
        return;

        async Task<PredictedToken> PredictAsync()
        {
            await foreach (var token in pipeline.GenerateAsync(rows[0], 1, ct)) return token;
            throw new InvalidOperationException("Expected a prediction after checkpoint restore.");
        }
    }

    public static async Task RunAsync(string directory, CancellationToken ct)
    {
        var config = DecoderConfig.Read(directory) with { NumHiddenLayers = 2, EosTokenId = null };
        config.Validate();
        if (config.Shape is not { Heads: 9, KeyValueHeads: 3, HeadWidth: 64, Vocabulary: 49152, Tied: true })
            throw new InvalidDataException("This benchmark requires the SmolLM2 135M weights.");
        var weights = new SafeTensorArchive(directory);
        var ids = Enumerable.Range(0, 32).Select(x => 123 * x + 24).ToArray();
        foreach (int precision in new[] { 4, 2 })
        {
            var full = await PredictAsync(precision, 32);
            var segmented = await PredictAsync(precision, 7);
            double drift = Math.Abs(full.Score - segmented.Score);
            if (full.Id != segmented.Id || !double.IsFinite(drift) || drift > (precision == 4 ? .001 : .25))
                throw new ArithmeticException("Chunked generation changed the final prediction.");
            var single = await StepAsync(precision, false);
            var split = await StepAsync(precision, true);
            if (single.Version != 1 || single.Examples != split.Examples || single.Version != split.Version ||
                Math.Abs(single.Loss - split.Loss) > 2e-5 || Math.Abs(single.GradientNorm - split.GradientNorm) > 2e-5)
                throw new ArithmeticException("Unexpected remote projection loss or gradient.");
            Console.WriteLine(JsonSerializer.Serialize(new { precision, token = full.Id, drift, single, split }));
        }
        await LargeGradientAsync(config, weights, ct);
        await CacheSessionsAsync(config, weights, ct);
        await InterruptedCacheAsync(config, weights, ct);
        return;

        async Task<PredictedToken> PredictAsync(int precision, int chunk)
        {
            var definition = new StageDefinition(config, new Workload(32, chunk, WeightBytes: precision), new LayerRange(0, 2));
            await using var pipeline = new DecoderPipeline([new DecoderStage(definition, weights, Budget, ct: ct)]);
            await foreach (var token in pipeline.GenerateAsync(ids, 1, ct)) return token;
            throw new InvalidDataException("Generation produced no prediction.");
        }

        async Task<StepReport> StepAsync(int precision, bool split)
        {
            var job = new Workload(256, 256, AdapterRank: 4, WeightBytes: precision, ReturnToEmbedding: split);
            var ranges = split ? new LayerRange[] { new(0, 1), new(1, 1) } : [new LayerRange(0, 2)];
            await using var pipeline = new DecoderPipeline(ranges.Select(layer =>
                new DecoderStage(new StageDefinition(config, job, layer), weights, Budget, ct: ct)));
            // 194 positions force a tiled projection in FP32, with one causal mask shared by both layers.
            var sequence = Enumerable.Range(0, precision == 4 ? 179 : 9).Select(i => 33 + 131 * i).ToArray();
            var step = await pipeline.TrainBatchAsync([sequence, ids[..17]], .08, .1, ct);
            if (!double.IsFinite(step.Loss) || !(step.GradientNorm > 0) || !double.IsFinite(step.GradientNorm))
                throw new ArithmeticException("Invalid update.");
            var checkpoint = await pipeline.SnapshotAsync(ct);
            await pipeline.RestoreAsync(checkpoint, ct);
            await foreach (var _ in pipeline.GenerateAsync(ids, 1, ct)) { }
            var next = await pipeline.TrainBatchAsync([ids[..6]], .08, .1, ct);
            if (next.Version != 2 || !double.IsFinite(next.GradientNorm))
                throw new ArithmeticException("Unable to train after inference.");
            return step;
        }
    }

    private static async Task CacheSessionsAsync(DecoderConfig config, IWeights weights, CancellationToken ct)
    {
        var definition = new StageDefinition(config, new Workload(64, 16, ConcurrentSequences: 2), new LayerRange(0, 1));
        await using var stage = new DecoderStage(definition, weights, Budget, ct: ct);
        long idle = TorchSharp.torch.Tensor.TotalCount;
        var left = Guid.NewGuid();
        var right = Guid.NewGuid();
        var extra = Guid.NewGuid();
        int[] first = [1, 23, 4, 66, 827, 99, 214, 90, 8, 92, 82, 98, 1, 302];
        int[] second = [42, 331, 84];
        await AppendAsync(left, 0, first);
        await AppendAsync(right, 0, second);
        await ExpectRejectionAsync(extra, 0);
        await ExpectRejectionAsync(right, 1);
        var leftState = await AppendAsync(left, first.Length, [5]);
        var rightState = await AppendAsync(right, second.Length, [5]);
        await ReleaseAsync(left);
        await ReleaseAsync(right);
        await ReleaseAsync(right);
        foreach (var (prefix, expected) in new[] { (first, leftState), (second, rightState) })
        {
            await AppendAsync(extra, 0, prefix);
            var actual = await AppendAsync(extra, prefix.Length, [5]);
            if (!actual.AsSpan().SequenceEqual(expected)) throw new ArithmeticException("Sequences shared KV state.");
            await ReleaseAsync(extra);
        }
        if (TorchSharp.torch.Tensor.TotalCount != idle)
            throw new InvalidOperationException("A released session retained native KV storage.");
        Console.WriteLine(JsonSerializer.Serialize(new { cacheIsolation = true, idleTensors = idle }));
        return;

        async Task<float[]> AppendAsync(Guid id, int position, int[] ids) =>
            (await stage.RunAsync(new(DecoderOp.Decode, id, position, Tokens: ids), ct)).Activations
            ?? throw new InvalidDataException("Missing intermediate states.");
        async Task ReleaseAsync(Guid id) => await stage.RunAsync(new(DecoderOp.Release, id), ct);
        async Task ExpectRejectionAsync(Guid id, int position)
        {
            try { await AppendAsync(id, position, [123]); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Accepted a full or out-of-order cache.");
        }
    }

    private static async Task InterruptedCacheAsync(DecoderConfig config, IWeights weights, CancellationToken ct)
    {
        var definition = new StageDefinition(config, new Workload(64, 16), new LayerRange(0, 1));
        var interruption = new InterruptProjection();
        await using var stage = new DecoderStage(definition, weights, Budget, ct: ct, deviceExtension: interruption);
        long idle = TorchSharp.torch.Tensor.TotalCount;
        var id = Guid.NewGuid();
        for (int i = 0; i < 16; ++i)
        {
            await stage.RunAsync(new(DecoderOp.Decode, id, Tokens: [5, 16, 3]), ct);
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(ct);
            interruption.Arm(interrupted);
            try
            {
                await stage.RunAsync(new(DecoderOp.Decode, id, 3, Tokens: [80, 14]), interrupted.Token);
                throw new InvalidOperationException("The interrupted native stage returned a result.");
            }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { }
            if (TorchSharp.torch.Tensor.TotalCount != idle)
                throw new InvalidOperationException("An interrupted chunk retained KV tensors after peer loss.");
            // Deliberately omit Release on alternate attempts to simulate a disconnected caller.
            if ((i & 1) == 1) await stage.RunAsync(new(DecoderOp.Release, id), ct);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { interruptedAfterCacheAppend = 16, idle }));
    }

    private sealed class InterruptProjection : IFrozenLinearDevice
    {
        private CancellationTokenSource? _interrupted;
        private int _remaining;

        internal void Arm(CancellationTokenSource interrupted) => (_interrupted, _remaining) = (interrupted, 4);

        public bool TryForward(TorchSharp.torch.Tensor input, TorchSharp.torch.Tensor weight,
            out TorchSharp.torch.Tensor output)
        {
            // Q, K, V followed by the output projection after the two cache writes.
            if (--_remaining == 0) _interrupted!.Cancel();
            output = null!;
            return false;
        }

        public bool TryBackward(TorchSharp.torch.Tensor gradient, TorchSharp.torch.Tensor weight,
            out TorchSharp.torch.Tensor output) => throw new InvalidOperationException("Unexpected training pass.");
    }

    private static async Task LargeGradientAsync(DecoderConfig config, IWeights weights, CancellationToken ct)
    {
        var definition = new StageDefinition(config, new Workload(5, 5, AdapterRank: 4), new LayerRange(0, 1));
        await using var stage = new DecoderStage(definition, weights, Budget, ct: ct);
        var id = Guid.NewGuid();
        var output = await stage.RunAsync(new(DecoderOp.Forward, id, Tokens: [41, 37, 29]), ct);
        var upstream = Enumerable.Range(0, output.Activations!.Length).Select(x => (x % 13 - 6) * 1e22f).ToArray();
        await stage.RunAsync(new(DecoderOp.Backward, id, Activations: upstream), ct);
        var prepared = await stage.RunAsync(new(DecoderOp.Prepare, id), ct);
        if (!double.IsFinite(prepared.SquaredNorm) || prepared.SquaredNorm <= float.MaxValue)
            throw new ArithmeticException("The widened reduction did not preserve the large finite norm.");
        var step = .01 / Math.Sqrt(prepared.SquaredNorm);
        await stage.RunAsync(new(DecoderOp.Commit, id, StepSize: step), ct);
        var result = await stage.RunAsync(new(DecoderOp.Snapshot, id, Version: 1), ct);
        await stage.RunAsync(new(DecoderOp.Restore, id, Version: 1, Checkpoint: result.Checkpoint), ct);
        Console.WriteLine(JsonSerializer.Serialize(new { prepared.SquaredNorm, step, result.Version }));
    }
}
