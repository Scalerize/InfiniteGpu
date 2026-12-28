using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;
using TorchSharp;

namespace InfiniteGPU.LoraTests;

internal static partial class TrainingTests
{
    private static readonly int[][] Inputs =
    [
        [1, 2, 3, 5], [2, 7], [5, 1, 8, 3, 1, 2, 1, 17], [2, 3, 15, 5, 1, 20], [3, 5, 3],
        [20, 1, 2, 3, 17, 15, 4], [22, 24, 27, 35, 44], [1, 7, 28, 29, 21, 2, 9], [2, 9, 1]
    ];
    private const double Rate = .1;
    private static readonly int Tokens = Inputs.Sum(s => s.Length - 1);

    internal static async Task RunAsync(CancellationToken ct)
    {
        torch.set_num_threads(1);
        await VerifyTrainingProfilesAsync(ct);
        await VerifyWeightsAsync(tied: true, projectFirst: true, ct);
        await VerifyWeightsAsync(tied: true, projectFirst: false, ct);
        await VerifyWeightsAsync(tied: false, projectFirst: false, ct);
        await VerifyTensorTrainingAsync(ct);
        await VerifyStreamingAsync(ct);
        await VerifyActivationCheckpointsAsync(ct);
        await VerifyPagedEvaluationAsync(ct);
        await VerifyTrainingOnlyAsync(ct);
        await VerifyLocalAdapterAsync(ct);
        await VerifyAdjacentAsync(ct);
        await VerifyPackingAsync(ct);
        await VerifySelectiveStatesAsync(ct);
        await VerifyRecoveryAsync(ct);
        await VerifyDrainAndRestoreAsync(ct);
        await VerifyProtocolAsync(ct);
        Console.WriteLine("PASS LoRA microbatch training, ordered barriers, clipping, cancellation and recovery.");
    }

    private static async Task VerifyWeightsAsync(bool tied, bool projectFirst, CancellationToken ct)
    {
        using var model = new ModelFixture(tied);
        await using var mono = model.Open(1, 1, projectFirst).Pipeline;
        var initial = await mono.SnapshotAsync(ct);
        var original = AdapterWeights.Read(initial);
        var deltas = new double[original.Length];
        double mean = 0;
        // Independent, unclipped updates on the exact same initial state. Weight by supervised tokens.
        foreach (var sample in Inputs)
        {
            await mono.RestoreAsync(initial, ct);
            var report = await mono.TrainStepAsync(sample, Rate, 1e6, ct);
            var fraction = (double)(sample.Length - 1) / Tokens;
            var values = AdapterWeights.Read(await mono.SnapshotAsync(ct));
            for (var i = 0; i < original.Length; ++i) deltas[i] += (values[i] - original[i]) * fraction;
            mean += fraction * report.Loss;
        }
        var expectedNorm = Math.Sqrt(deltas.Sum(x => x * x)) / Rate;
        Require(expectedNorm > 1e-4);
        var limit = expectedNorm * .6;
        var expected = original.Select((value, i) => (float)(value + deltas[i] * .6)).ToArray();
        await mono.RestoreAsync(initial, ct);
        var serial = await mono.TrainBatchAsync(Inputs, Rate, limit, ct);
        Require(serial.Version == 1 && serial.Examples == Tokens && Math.Abs(serial.Loss - mean) <= 1e-6);
        Require(Math.Abs(serial.GradientNorm - expectedNorm) < 1e-5);
        var serialWeights = AdapterWeights.Read(await mono.SnapshotAsync(ct));
        var analyticError = AdapterWeights.Compare(expected, serialWeights, 1e-6);
        var serialSecond = await mono.TrainBatchAsync(Inputs, Rate, limit, ct);
        var final = AdapterWeights.Read(await mono.SnapshotAsync(ct));
        foreach (var (count, window) in new[] { (2, 1), (2, 2), (3, 4), (4, 3) })
        {
            var (candidate, stages, probe) = model.Open(count, window, projectFirst);
            await using var pipeline = candidate;
            if (window > 1)
                foreach (var stage in stages)
                    stage.Before = (request, token) => request.Op is DecoderOp.Forward or DecoderOp.Backward or DecoderOp.Loss
                        ? Task.Delay(1, token) : Task.CompletedTask;
            var report = await pipeline.TrainBatchAsync(Inputs, Rate, limit, ct);
            Require(report.Version == 1 && report.Examples == Tokens && Math.Abs(report.Loss - mean) < 1e-5);
            Require(Math.Abs(report.GradientNorm - expectedNorm) < 1e-5);
            var error = AdapterWeights.Compare(serialWeights, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 2e-6);
            var second = await pipeline.TrainBatchAsync(Inputs, Rate, limit, ct);
            Require(second.Version == 2 && Math.Abs(second.Loss - serialSecond.Loss) <= 1e-5);
            var checkpoint = await pipeline.SnapshotAsync(ct);
            var finalError = AdapterWeights.Compare(final, AdapterWeights.Read(checkpoint), 2e-6);
            Require(probe.Active == 0 && probe.Peak <= Math.Min(window, count));
            Require(probe.Frames == 6 && probe.MaxTokens <= 16 && probe.PackedSequences == 18);
            if (window > 1) Require(probe.Peak > 1);
            if (count > 2) Require(probe.Mixed > 0);
            await using var inference = model.Open(count, 2, projectFirst, inferenceOnly: true).Pipeline;
            await inference.RestoreAsync(checkpoint, ct);
            var first = await PredictAsync(pipeline, ct);
            await using (var stream = inference.GenerateAsync([1, 2, 3], 2, ct).GetAsyncEnumerator(ct))
            {
                Require(await stream.MoveNextAsync());
                await RejectAsync<InvalidOperationException>(() => inference.RestoreAsync(checkpoint, ct));
                Require(await stream.MoveNextAsync());
            }
            var restored = await PredictAsync(inference, ct);
            Require(first.Id == restored.Id && Math.Abs(first.Score - restored.Score) < 1e-5);
            await RejectAsync<ArgumentException>(() => inference.TrainBatchAsync(Inputs, Rate, limit, ct));
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                tied, projectFirst, count, window, report, analyticError, error, finalError,
                probe.Peak, probe.Mixed, probe.Frames, probe.PackedSequences, restored.Id
            }, JsonSerializerOptions.Web));
        }
    }

    private static async Task VerifyStreamingAsync(CancellationToken ct)
    {
        foreach (var (tied, projectFirst, absolute) in new[]
            { (true, true, false), (true, false, false), (false, false, false), (true, true, true) })
        {
            // The vocabulary spans two conversion tiles. Place targets on both sides of that boundary.
            // The absolute variant has only a packed transposed QKV matrix, including in row mode.
            using var model = new ModelFixture(tied, vocabulary: 49013, absolute: absolute);
            int[][] batch = [[1, 2, 44021, 4], [49001, 7, 9], [2, 4, 48519, 3, 1, 2, 1, 17], [2, 9, 1]];
            await using var whole = model.Open(1, 1, projectFirst).Pipeline;
            await using var split = model.Open(3, 2, projectFirst, stream: true).Pipeline;
            double maximum = 0;
            for (int step = 0; step < 3; step++)
            {
                var a = await whole.TrainBatchAsync(batch, Rate, 1, ct);
                var b = await split.TrainBatchAsync(batch, Rate, 1, ct);
                Require(a.Version == b.Version && a.Examples == b.Examples && a.GradientNorm > 0);
                Require(Math.Abs(a.Loss - b.Loss) < 1e-5 && Math.Abs(a.GradientNorm - b.GradientNorm) < 1e-5);
                maximum = Math.Max(maximum, AdapterWeights.Compare(AdapterWeights.Read(await whole.SnapshotAsync(ct)),
                    AdapterWeights.Read(await split.SnapshotAsync(ct)), 2e-6));
            }
            await using var inference = model.Open(3, 2, projectFirst, inferenceOnly: true, stream: true).Pipeline;
            await inference.RestoreAsync(await split.SnapshotAsync(ct), ct);
            var expected = await PredictAsync(whole, ct);
            var evaluated = await PredictAsync(inference, ct);
            Require(expected.Id == evaluated.Id && Math.Abs(expected.Score - evaluated.Score) < 1e-5);
            Console.WriteLine($"PASS streamed LoRA tied={tied} projectFirst={projectFirst} absolute={absolute} max error={maximum:E3}");
        }
    }

    private static async Task VerifyAdjacentAsync(CancellationToken ct)
    {
        using var dense = new ModelFixture(true);
        using var paired = new ModelFixture(true, adjacent: true);
        foreach (bool stream in new[] { false, true })
        {
            await using var reference = dense.Open(1, 1, true).Pipeline;
            await using var split = paired.Open(3, 2, true, stream: stream).Pipeline;
            double error = 0;
            for (int i = 0; i < 4; i++)
            {
                var a = await reference.TrainBatchAsync(Inputs, Rate, 1, ct);
                var b = await split.TrainBatchAsync(Inputs, Rate, 1, ct);
                Require(Math.Abs(a.Loss - b.Loss) < 1e-5 && Math.Abs(a.GradientNorm - b.GradientNorm) < 1e-5);
                error = Math.Max(error, AdapterWeights.Compare(AdapterWeights.Read(await reference.SnapshotAsync(ct)),
                    AdapterWeights.Read(await split.SnapshotAsync(ct)), 2e-6));
            }
            // An exported adapter remains in the source model's row order.
            await using var restored = dense.Open(3, 2, true, inferenceOnly: true).Pipeline;
            await restored.RestoreAsync(await split.SnapshotAsync(ct), ct);
            var expected = await PredictAsync(restored, ct);
            var actual = await PredictAsync(split, ct);
            Require(actual.Id == expected.Id && Math.Abs(actual.Score - expected.Score) < 1e-5);
            Console.WriteLine($"PASS GGML adjacent pairs → HF LoRA stream={stream} max error={error:E3}");
        }
    }

    private static async Task VerifyPackingAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(true);
        var (packed, _, first) = model.Open(2, 2, true, chunk: 16);
        var (plain, _, second) = model.Open(2, 2, true, chunk: 5);
        await using var together = packed;
        await using var apart = plain;
        int[][] rows = [[1, 4, 3, 5, 6, 8], [9, 20, 2, 31, 1, 5], [2, 2, 2, 2, 2, 2]];
        for (var step = 0; step < 3; step++)
        {
            var a = await together.TrainBatchAsync(rows, Rate, 1, ct);
            var b = await apart.TrainBatchAsync(rows, Rate, 1, ct);
            Require(a.Version == b.Version && a.Examples == 15 && b.Examples == 15);
            Require(Math.Abs(a.Loss - b.Loss) < 2e-6 && Math.Abs(a.GradientNorm - b.GradientNorm) < 1e-5);
            AdapterWeights.Compare(AdapterWeights.Read(await together.SnapshotAsync(ct)),
                AdapterWeights.Read(await apart.SnapshotAsync(ct)), 2e-6);
        }
        Require(first.Frames == 3 && first.PackedSequences == 9 && first.MaxTokens == 15);
        Require(second.Frames == 9 && second.PackedSequences == 0 && second.MaxTokens == 5);

        var (wide, _, probe) = model.Open(2, 2, true, chunk: 640);
        await using var bounded = wide;
        var many = Enumerable.Repeat(new[] { 1, 2 }, DecoderRequest.MaxPackedSequences + 1).ToArray();
        await bounded.TrainBatchAsync(many, Rate, 1, ct);
        Require(probe.Frames == 2 && probe.PackedSequences == many.Length && probe.MaxTokens == 129);
        probe.Clear();
        var longRow = Enumerable.Range(0, DecoderRequest.MaxPackedTokens + 2).Select(i => i % 47).ToArray();
        var result = await bounded.TrainBatchAsync([longRow, rows[1], rows[2]], Rate, 1, ct);
        Require(result.Examples == longRow.Length + 9 && probe.Frames == 2 && probe.PackedSequences == 2 &&
            probe.MaxTokens == longRow.Length - 1);
        var lengths = new[] { 14, 15, 14, 19, 16, 14, 19, 18 };
        var corpus = lengths.Select(n => Enumerable.Range(0, n + 1).ToArray()).ToArray();
        await using var reference = model.Open(1, 1, true, chunk: 19).Pipeline;
        var baseline = await reference.TrainBatchAsync(corpus, Rate, 1, ct);
        var expected = AdapterWeights.Read(await reference.SnapshotAsync(ct));
        foreach (var (count, maximum) in new[] { (2, 67), (3, 49), (4, 37) })
        {
            var (candidate, _, metrics) = model.Open(count, 4, true, chunk: 128);
            await using var placed = candidate;
            var report = await placed.TrainBatchAsync(corpus, Rate, 1, ct);
            Require(metrics.Frames == count && metrics.MaxTokens == maximum);
            Require(report.Examples == 129 && Math.Abs(report.Loss - baseline.Loss) <= 2e-6);
            AdapterWeights.Compare(expected, AdapterWeights.Read(await placed.SnapshotAsync(ct)), 2e-6);
        }
    }

    private static async Task VerifyDrainAndRestoreAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(true);
        var (candidate, stages, probe) = model.Open(3, 2, true);
        await using var pipeline = candidate;
        var saved = await pipeline.SnapshotAsync(ct);
        var original = AdapterWeights.Read(saved);
        int restored = 0;
        stages[0].Before = (request, _) =>
        {
            if (request.Op == DecoderOp.Restore) ++restored;
            return Task.CompletedTask;
        };
        byte[][] payload = [.. saved.Stages];
        payload[^1] = [];
        await RejectAsync<ArgumentException>(() => pipeline.RestoreAsync(new(1, payload), ct));
        Require(restored == 0 && pipeline.Version == 0);
        AdapterWeights.Compare(original, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 0);
        // A corrupt late peer can reject its input after the earlier stages have already restored.
        // Do not allow any computation until all three have been brought back to one checkpoint.
        payload[^1] = [.. saved.Stages[^1]];
        BitConverter.GetBytes(float.NaN).CopyTo(payload[^1], payload[^1].Length - sizeof(float));
        await RejectAsync<InvalidDataException>(() => pipeline.RestoreAsync(new(1, payload), ct));
        Require(restored == 1);
        await RejectAsync<InvalidOperationException>(() => pipeline.SnapshotAsync(ct));
        await RejectAsync<InvalidOperationException>(() => PredictAsync(pipeline, ct));
        await RejectAsync<InvalidOperationException>(() => pipeline.TrainBatchAsync(Inputs, Rate, 1, ct));
        await pipeline.RestoreAsync(saved, ct);
        AdapterWeights.Compare(original, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 0);

        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool drained = false;
        stages[0].Before = async (request, token) =>
        {
            if (request is not { Op: DecoderOp.Forward, Position: 1 }) return;
            using var broken = token.Register(static () => throw new InvalidOperationException("Cancel failed."));
            blocked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { drained = true; }
        };
        stages[1].Before = async (request, token) =>
        {
            if (request.Op != DecoderOp.Forward) return;
            await blocked.Task.WaitAsync(token);
            throw new IOException("Synthetic peer failure.");
        };
        stages[2].Before = (request, _) =>
        {
            if (request.Op == DecoderOp.Abort) Require(drained);
            return Task.CompletedTask;
        };
        await RejectAsync<IOException>(() => pipeline.TrainBatchAsync(Inputs, Rate, 1, ct));
        Require(drained && probe.Active == 0);
        AdapterWeights.Compare(original, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 0);
        foreach (var stage in stages) stage.Before = null;
        Require((await pipeline.TrainBatchAsync(Inputs, Rate, 1, ct)).Version == 1);
    }

    private static async Task VerifyRecoveryAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(true);
        var (candidate, stages, probe) = model.Open(3, 4, true);
        await using var pipeline = candidate;
        var original = await pipeline.SnapshotAsync(ct);
        var weights = AdapterWeights.Read(original);
        await RejectAsync<ArgumentException>(() => pipeline.TrainBatchAsync([], Rate, 1, ct));
        await RejectAsync<ArgumentException>(() => pipeline.TrainBatchAsync([[1]], Rate, 1, ct));
        await RejectAsync<ArgumentException>(() => pipeline.TrainBatchAsync([[1, 47]], Rate, 1, ct));
        await RejectAsync<ArgumentException>(() => pipeline.TrainBatchAsync([new int[18]], Rate, 1, ct));
        await RejectAsync<ArgumentException>(() => pipeline.TrainBatchAsync(Inputs, double.NaN, 1, ct));
        await RejectAsync<ArithmeticException>(() => pipeline.TrainBatchAsync(Inputs, Rate, double.Epsilon, ct));
        Require(probe.Active == 0 && pipeline.Version == 0);
        AdapterWeights.Compare(weights, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 0);

        using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stages[1].Before = (request, _) =>
        {
            if (request is { Op: DecoderOp.Backward, Position: 1 }) abort.Cancel();
            return Task.CompletedTask;
        };
        await RejectAsync<OperationCanceledException>(() => pipeline.TrainBatchAsync(Inputs, Rate, 1, abort.Token));
        Require(probe.Active == 0 && pipeline.Version == 0);
        AdapterWeights.Compare(weights, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 0);

        stages[1].Before = (request, _) => request.Op == DecoderOp.Prepare
            ? throw new IOException("Injected prepare failure.") : Task.CompletedTask;
        await RejectAsync<IOException>(() => pipeline.TrainBatchAsync(Inputs, Rate, 1, ct));
        Require(probe.Active == 0 && pipeline.Version == 0);
        AdapterWeights.Compare(weights, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 0);

        stages[1].Before = (request, _) => request.Op == DecoderOp.Commit
            ? throw new IOException("Injected partial commit.") : Task.CompletedTask;
        await RejectAsync<IOException>(() => pipeline.TrainBatchAsync(Inputs, Rate, 1, ct));
        await RejectAsync<InvalidOperationException>(() => pipeline.SnapshotAsync(ct));
        await RejectAsync<InvalidOperationException>(() => pipeline.TrainBatchAsync(Inputs, Rate, 1, ct));
        stages[1].Before = null;
        await pipeline.RestoreAsync(original, ct);
        AdapterWeights.Compare(weights, AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 0);
        var repeated = await pipeline.TrainBatchAsync(Inputs, Rate, 1, ct);
        await using var mono = model.Open(1, 1, true).Pipeline;
        var clean = await mono.TrainBatchAsync(Inputs, Rate, 1, ct);
        Require(Math.Abs(clean.Loss - repeated.Loss) < 1e-6);
        AdapterWeights.Compare(AdapterWeights.Read(await mono.SnapshotAsync(ct)),
            AdapterWeights.Read(await pipeline.SnapshotAsync(ct)), 1e-6);
    }

    private static async Task VerifyProtocolAsync(CancellationToken ct)
    {
        using var model = new ModelFixture(false);
        var (candidate, stages, _) = model.Open(1, 2, false);
        await using var pipeline = candidate;
        var stage = stages[0];
        var session = Guid.NewGuid();
        var input = new DecoderRequest(DecoderOp.Forward, session, Tokens: [1, 2]);
        var labels = new DecoderRequest(DecoderOp.Loss, session, Tokens: [2, 3], StepSize: .5);
        Task<DecoderReply> Run(DecoderRequest command) => stage.RunAsync(
            DecoderCodec.ReadRequest(DecoderCodec.Encode(command)), ct).AsTask();
        var packed = input with { SequenceLengths = [1, 1] };
        var encoded = DecoderCodec.Encode(packed);
        Require(DecoderCodec.ReadRequest(encoded).SequenceLengths!.SequenceEqual(new[] { 1, 1 }));
        await RejectAsync<InvalidDataException>(() => Run(packed with { SequenceLengths = [2, 1] }));
        await RejectAsync<InvalidDataException>(() => Run(packed with { SequenceLengths = [0, 2] }));
        await RejectAsync<InvalidDataException>(() => Run(packed with { SequenceLengths = [2] }));
        await RejectAsync<InvalidDataException>(() => Run(packed with { Op = DecoderOp.Decode }));
        encoded[^4] = 2;
        await RejectAsync<InvalidDataException>(() => Task.FromResult(DecoderCodec.ReadRequest(encoded)));
        await RejectAsync<InvalidDataException>(() => Task.FromResult(DecoderCodec.ReadRequest(encoded.AsSpan(0, encoded.Length - 1))));
        await Run(input);
        await RejectAsync<InvalidOperationException>(() => Run(input));
        await Run(input with { Position = 1 });
        await RejectAsync<InvalidOperationException>(() => Run(input with { Position = 2 }));
        await RejectAsync<InvalidOperationException>(() => Run(labels with { Position = 1 }));
        await RejectAsync<InvalidDataException>(() => Run(labels with { StepSize = double.NaN }));
        await Run(labels);
        await RejectAsync<InvalidOperationException>(() => Run(labels));
        await RejectAsync<InvalidOperationException>(() => Run(new(DecoderOp.Prepare, session, 2)));
        await RejectAsync<InvalidDataException>(() => Run(labels with { Position = 1, StepSize = .6 }));
        await Run(labels with { Position = 1 });
        await RejectAsync<InvalidOperationException>(() => Run(new(DecoderOp.Commit, session, 2, StepSize: Rate)));
        await RejectAsync<InvalidOperationException>(() => Run(new(DecoderOp.Prepare, session, 3)));
        await Run(new(DecoderOp.Prepare, session, 2));
        await RejectAsync<InvalidOperationException>(() => Run(new(DecoderOp.Commit, session, 1, StepSize: Rate)));
        await Run(new(DecoderOp.Abort, session));
        Require((await pipeline.SnapshotAsync(ct)).Version == 0);
    }

    private static async Task<PredictedToken> PredictAsync(DecoderPipeline pipeline, CancellationToken ct)
    {
        await foreach (var token in pipeline.GenerateAsync([1, 2, 3], 1, ct)) return token;
        throw new InvalidDataException("Missing next token.");
    }

    private static async Task RejectAsync<TError>(Func<Task> run) where TError : Exception
    {
        try { await run(); }
        catch (TError) { return; }
        throw new InvalidOperationException($"Expected {typeof(TError).Name}.");
    }

    private static void Require(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidDataException($"LoRA test failed at line {line}.");
    }
}
