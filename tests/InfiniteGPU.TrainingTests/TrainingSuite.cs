using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Training;

namespace InfiniteGPU.TrainingTests;

internal sealed class TrainingSuite(string fixtures)
{
    private readonly byte[] _model = File.ReadAllBytes(Path.Combine(fixtures, "training_model.onnx"));
    private readonly byte[] _optimizer = File.ReadAllBytes(Path.Combine(fixtures, "optimizer_model.onnx"));
    private readonly byte[] _source = File.ReadAllBytes(Path.Combine(fixtures, "checkpoint"));
    private readonly byte[] _eval = File.ReadAllBytes(Path.Combine(fixtures, "eval_model.onnx"));
    private readonly float[] _inputs = [-3, -2, -1, 0, 1, 2, 3];
    private readonly float[] _labels = [-5.5f, -3.5f, -1.5f, 0.5f, 2.5f, 4.5f, 6.5f];

    internal async Task VerifySandboxAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var round = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.LocalSgd, 0, Guid.NewGuid());
        using var pool = new TrainingWorkerPool(TimeSpan.FromSeconds(30), 16L * 1024 * 1024);
        var part = await TrainAsync(_source, round, 0, 2, limit.Token, epochs: 1, pool: pool);
        var retry = await TrainAsync(_source, round, 0, 2, limit.Token, epochs: 1, pool: pool);
        // A retry of the full seed must reset the already-updated native model in the same container.
        Check(part.Checkpoint.SequenceEqual(retry.Checkpoint) && pool.ProcessStarts == 1 && pool.SessionReuses == 0,
            "idempotent training in one isolated process");
        var second = await TrainAsync(_source, round, 1, 2, limit.Token, epochs: 1, pool: pool);
        TrainingCheckpoint[] parts = [part, second];
        var result = await AggregateAsync(_source, parts, Aggregation(round, parts), limit.Token, pool);
        Check(pool.ProcessStarts == 1 && pool.SessionReuses == 1, "one process for worker retries and final aggregation");
        Near(16.25, result.Report.MeanLoss, 1e-5, "isolated weighted L2 loss");
        Console.WriteLine("PASS one isolated worker, deterministic retry, two shards and final aggregate");

        using var stalled = new TrainingWorkerPool(TimeSpan.FromSeconds(30), 16L * 1024 * 1024, TimeSpan.FromSeconds(5));
        bool waiting = false;
        try
        {
            await TrainingWorkerClient.AggregateAsync(_model, _optimizer, Aggregation(round, parts),
                async (location, token) =>
                {
                    if (location == "source") return _source;
                    waiting = true;
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    throw new InvalidOperationException("Stalled download unexpectedly completed.");
                }, null, limit.Token, stalled);
            throw new InvalidDataException("Stalled training transfer did not expire.");
        }
        catch (InvalidOperationException failure) when (waiting &&
            failure.Message.Contains("transfer deadline", StringComparison.Ordinal))
        {
            Console.WriteLine("PASS stalled checkpoint transfer interrupted before native execution");
        }
    }

    internal async Task VerifyAsync(string? outputDirectory)
    {
        await TrainingPipeChecks.RunAsync();
        VerifyBoundaries();
        // Exercise the same parent ORT inference dependency as WinUI before launching ORT Training children.
        Console.WriteLine($"Desktop inference runtime: {OrtEnv.Instance().GetVersionString()}");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = limit.Token;
        await VerifyAdmissionAsync(token);
        var started = Stopwatch.GetTimestamp();
        var reference = await TrainAsync(_source, null, 0, 1, token, epochs: 3);
        Console.WriteLine($"Single worker, 3 epochs: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
        Check(reference.Report.BatchCount == 3 && reference.Report.OptimizerSteps == 3, "single-device step count");
        await VerifyLegacyAxisNamesAsync(reference, token);
        var fromReference = await TrainAsync(reference.Checkpoint, null, 0, 1, token, epochs: 1);
        var output = outputDirectory is null ? null : Directory.CreateDirectory(outputDirectory);
        if (output is not null)
            await File.WriteAllBytesAsync(Path.Combine(output.FullName, "single.ckpt"), reference.Checkpoint, token);
        foreach (var count in new[] { 2, 3, 4 })
        {
            var current = await VerifyDistributedAsync(count, fromReference.Report.MeanLoss, token);
            if (output is not null)
            {
                var name = count == 2 ? "distributed.ckpt" : $"distributed-{count}.ckpt";
                await File.WriteAllBytesAsync(Path.Combine(output.FullName, name), current, token);
            }
        }

        await VerifySynchronousAsync(output, token);
        var partial = await TrainAsync(_source, null, 0, 1, token, epochs: 2, batch: 3, accumulation: 2);
        Check(partial.Report.BatchCount == 6 && partial.Report.OptimizerSteps == 4, "gradient accumulation and partial final batch");
        await TestCancellationAsync();
        await VerifyCacheLifetimeAsync(token);
        await VerifyReleaseAsync();
        Console.WriteLine("PASS Local-SGD runtime, gradients, first and last batches, stale seed, malformed metadata, corruption and cancellation");
    }

    private async Task VerifyLegacyAxisNamesAsync(TrainingCheckpoint reference, CancellationToken token)
    {
        var training = Onnx.ModelProto.Parser.ParseFrom(_model);
        training.Graph.Input.Single(p => p.Name == "features").Type.TensorType.Shape.Dim[0].DimParam = "batch";
        training.Graph.Input.Single(p => p.Name == "target").Type.TensorType.Shape.Dim[0].DimParam = "B";
        var result = await TrainingWorkerClient.TrainAsync(training.ToByteArray(), _optimizer, _source, _eval,
            [Tensor("features", _inputs)], [Tensor("target", _labels)], 3, 0, 1, 0, 1, .1m, null, null, token);
        Near(reference.Report.MeanLoss, result.Report.MeanLoss, 1e-6, "Legacy axes loss");
        Check(result.Report.TotalSampleCount == _inputs.Length &&
            result.Report.OptimizerSteps == reference.Report.OptimizerSteps, "Legacy axes samples and steps");
        Console.WriteLine("PASS legacy ONNX training with independently named batch axes and matching row counts");
    }

    private async Task VerifyAdmissionAsync(CancellationToken token)
    {
        using var pool = new TrainingWorkerPool(TimeSpan.FromSeconds(1), 65536, artifactByteLimit: _model.Length - 1);
        await ThrowsAsync<InvalidDataException>(() => TrainAsync(_source, null, 0, 1, token, pool: pool));
        await ThrowsAsync<InvalidDataException>(() => TrainingWorkerClient.TrainAsync(_model, _optimizer,
            _source, _eval, [Tensor(new string('f', 4097), _inputs)], [Tensor("target", _labels)],
            1, 0, 1, 0, 1, 0.1m, null, null, token));
        Check(pool.ProcessStarts == 0, "Training limits must be enforced before acquiring a worker.");
        Console.WriteLine("PASS local artifact quota and tensor metadata limits");
    }

    private async Task<byte[]> VerifyDistributedAsync(int count, double referenceLoss, CancellationToken token)
    {
        var current = _source;
        var round = TrainingShardPlanner.FirstRound(3, 1);
        double previous = double.PositiveInfinity;
        var started = Stopwatch.GetTimestamp();
        for (var index = 0; index < 3; ++index)
        {
            var workers = await Task.WhenAll(Enumerable.Range(0, count)
                .Select(rank => TrainAsync(current, round, rank, count, token)));
            var samples = workers.Select(part => part.Report.SampleCount).ToArray();
            Check(samples.Sum() == _inputs.Length && samples.Max() - samples.Min() == 1, "uneven data split");
            var spec = Aggregation(round, workers);
            var aggregate = await AggregateAsync(current, workers, spec, token);
            Check(aggregate.Report.RoundIndex == index && aggregate.Report.MeanLoss < previous, "loss and round progression");
            Check(aggregate.Report.SampleCount == _inputs.Length && aggregate.Report.OptimizerSteps == count, "global sample count");
            if (index == 0)
            {
                Near(16.25, aggregate.Report.MeanLoss, 1e-5, "weighted L2 loss");
                if (count == 2) await VerifyRejectionsAsync(current, workers, spec, token);
            }
            previous = aggregate.Report.MeanLoss;
            Console.WriteLine($"Distributed round {index + 1}, loss {previous:F9}, checkpoint {aggregate.Checkpoint.Length} bytes");
            current = aggregate.Checkpoint;
            if (!round.IsFinal)
            {
                round = TrainingShardPlanner.NextRound(round, aggregate.Report);
                await ThrowsAsync<InvalidDataException>(() => TrainAsync(_source, round, 0, count, token));
            }
        }
        Console.WriteLine($"{count} local workers + aggregator, 3 rounds including validation: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");

        // One more training step reports the loss before the optimizer update, an independent numerical check.
        var fromAggregate = await TrainAsync(current, null, 0, 1, token, epochs: 1, withEval: false);
        Near(referenceLoss, fromAggregate.Report.MeanLoss, 1e-5, "resumed loss");
        // MSE for y = 2x + .5 and E[x²] = 4, learning rate .1 on full batches.
        var expectedLoss = 16 * Math.Pow(.2, 6) + .25 * Math.Pow(.8, 6);
        Near(expectedLoss, fromAggregate.Report.MeanLoss, 1e-5, "analytical loss");
        Console.WriteLine($"PASS {count} workers, numerical convergence and restart: single {referenceLoss:F10}, distributed {fromAggregate.Report.MeanLoss:F10}");
        return current;
    }

    private async Task VerifySynchronousAsync(DirectoryInfo? output, CancellationToken token)
    {
        const int epochs = 2, batch = 3, configured = 2;
        var mono = await TrainAsync(_source, null, 0, 1, token, epochs, batch);
        var reference = await TrainAsync(mono.Checkpoint, null, 0, 1, token, epochs: 1);
        using var clients = new TrainingClients(configured);
        var round = TrainingShardPlanner.FirstRound(epochs, 1, TrainingShardPlanner.SynchronousSgd, batch, clients.TaskId);
        var source = _source;
        var observations = 0;
        while (true)
        {
            var count = TrainingShardPlanner.ActiveWorkers(round, configured);
            Check(count == (round.Index % 3 == 2 ? 1 : configured), "short batch workforce");
            Check(round.EpochOffset == round.Index / 3 && round.BatchOffset == (round.Index % 3) * batch,
                "global mini-batch order");
            var parts = await Task.WhenAll(Enumerable.Range(0, count)
                .Select(rank => TrainAsync(source, round, rank, count, token, epochs, batch, pool: clients[rank])));
            if (round.Index == 1)
            {
                var cold = await TrainAsync(source, round, 0, count, token, epochs, batch);
                Check(cold.Checkpoint.AsSpan().SequenceEqual(parts[0].Checkpoint), "cold restart after a compact checkpoint");
                await ThrowsAsync<InvalidDataException>(() =>
                    TrainAsync(source, round, 0, count, token, epochs, batch, basis: [1, 2, 3]));
                var malformed = source.ToArray();
                malformed[12] ^= 0x10;
                var invalid = round with { ExpectedSourceSha256 = Convert.ToHexString(SHA256.HashData(malformed)) };
                await ThrowsAsync<InvalidOperationException>(() =>
                    TrainAsync(malformed, invalid, 0, count, token, epochs, batch));
            }
            var spec = Aggregation(round, parts, configured);
            var result = await AggregateAsync(source, parts, spec, token, clients[0]);
            Check(result.Report.OptimizerSteps == 1 && result.Report.BatchCount == 1,
                "exactly one optimizer step per synchronous global batch");
            observations += result.Report.SampleCount;
            source = result.Checkpoint;
            Check(result.Report.Encoding == (spec.TrainingRound!.IsFinal ? TrainingCheckpointEncoding.Complete :
                TrainingCheckpointEncoding.GlobalParameters), "intermediate vector and final ORT checkpoint");
            if (spec.TrainingRound!.IsFinal) break;
            round = TrainingShardPlanner.NextRound(spec.TrainingRound!, result.Report);
        }
        Check(observations == _inputs.Length * epochs && round.Index == 5 && mono.Report.OptimizerSteps == 6,
            "global samples and optimizer steps");
        var probe = await TrainAsync(source, null, 0, 1, token, epochs: 1);
        Near(reference.Report.MeanLoss, probe.Report.MeanLoss, 1e-5, "synchronous SGD vs mini-batch SGD");
        if (output is not null)
        {
            await File.WriteAllBytesAsync(Path.Combine(output.FullName, "mini-single.ckpt"), mono.Checkpoint, token);
            await File.WriteAllBytesAsync(Path.Combine(output.FullName, "mini-sync.ckpt"), source, token);
        }
        Console.WriteLine($"PASS synchronous SGD, 2 epochs, global batches 3+3+1, 6 steps, single loss {reference.Report.MeanLoss:F10}, distributed {probe.Report.MeanLoss:F10}, processes {clients.Starts}, retained sessions {clients.Reuses}");
        Check(clients.Starts == 2 && clients.Reuses == 14, "reuse the native session on all subsequent assignments");
    }

    private static void VerifyBoundaries()
    {
        var offset = 0;
        for (var shard = 0; shard < 256; ++shard)
        {
            var range = TrainingShardPlanner.ComputeRange(int.MaxValue, shard, 256);
            Check(range.Offset == offset && range.Count > 0, "32-bit overflow or missing range");
            offset += range.Count;
        }
        Check(offset == int.MaxValue, "full coverage at the largest leading dimension");
        var (batches, steps) = TrainingShardPlanner.ComputeSteps(int.MaxValue, 10_000, 1, 10_000);
        Check(batches == int.MaxValue * 10_000L && steps == 214_749L * 10_000, "64-bit progress counters");

        var round = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.SynchronousSgd, 8);
        for (var samples = 4; samples <= 65; samples++)
        {
            var current = round with { ExpectedSamples = samples };
            var start = 0;
            while (true)
            {
                var active = TrainingShardPlanner.ActiveWorkers(current, 4);
                for (var rank = 0; rank < active; rank++)
                {
                    var range = TrainingShardPlanner.ComputeRange(current, samples, rank, active);
                    Check(start == range.Offset && range.Count > 0, "disjoint batch and rank coverage");
                    start += range.Count;
                }
                if (current.IsFinal) break;
                current = current with { Index = current.Index + 1, BatchOffset = start };
            }
            Check(start == samples, "synchronous SGD must consume every sample");
        }
    }

    private async Task VerifyRejectionsAsync(byte[] source, TrainingCheckpoint[] workers,
        SubtaskDto.ExecutionSpecDto spec, CancellationToken token)
    {
        var round = spec.TrainingRound!;
        var first = workers[0].Report;
        var second = workers[1].Report;
        foreach (var invalid in new[]
        {
            first with { ShardIndex = 1 },
            first with { SampleCount = 4 },
            first with { TotalSampleCount = 6 },
            first with { MeanLoss = double.NaN },
            first with { WorkloadSha256 = new string('A', 64) },
            first with { SourceSha256 = new string('B', 64) },
            first with { RoundIndex = 1 },
            first with { BatchCount = 2 }
        })
        {
            await ThrowsAsync<InvalidOperationException>(() => Task.FromResult(
                TrainingBarrier.Summarize(round, 2, 0, 1, [invalid, second], first.CheckpointSha256, first.CheckpointBytes)));
        }

        var corrupted = workers[0].Checkpoint.ToArray();
        corrupted[0] ^= 0x80;
        var replaced = new[] { workers[0] with { Checkpoint = corrupted }, workers[1] };
        await ThrowsAsync<InvalidDataException>(() => AggregateAsync(source, replaced, spec, token));
        // Even a report with a matching digest must not let a malformed vector enter the checkpoint.
        await RejectResignedAsync(corrupted);
        var nonFinite = workers[0].Checkpoint.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(nonFinite.AsSpan(TrainingCheckpointEncoding.HeaderBytes), float.NaN);
        await RejectResignedAsync(nonFinite);

        async Task RejectResignedAsync(byte[] content)
        {
            var forged = new TrainingCheckpoint(content, first with
            {
                CheckpointSha256 = Convert.ToHexString(SHA256.HashData(content))
            });
            var altered = new[] { forged, workers[1] };
            await ThrowsAsync<InvalidOperationException>(() => AggregateAsync(source, altered,
                Aggregation(round, altered), token));
        }

        await ThrowsAsync<InvalidDataException>(() => TrainAsync(source, null, 0, 1, token, labels: [1, 2]));
        await ThrowsAsync<InvalidOperationException>(() => TrainAsync(source, null, 0, 1, token,
            labels: [1, 2, 3, 4, 5, 6, float.NaN]));
    }

    private async Task TestCancellationAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ThrowsAsync<OperationCanceledException>(() => TrainAsync(_source, null, 0, 1, cts.Token, epochs: 10_000,
            onProgress: () => cts.Cancel()));
    }

    internal async Task VerifyReleaseAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var pool = new TrainingWorkerPool(TimeSpan.FromMilliseconds(100), 16L * 1024 * 1024);
        const int epochs = 10_000;
        var active = TrainingShardPlanner.FirstRound(epochs, epochs, TrainingShardPlanner.LocalSgd, 0, Guid.NewGuid());
        foreach (var request in new TrainingRoundDto?[] { active, null })
        {
            int events = 0;
            await ThrowsAsync<OperationCanceledException>(() =>
                TrainAsync(_source, request, 0, 1, limit.Token, epochs: epochs, pool: pool, onProgress: () =>
                {
                    if (++events == 2) pool.Release(); // first completed mini-batches, past startup and graph checks
                }));
            Check(events == 2 && !limit.IsCancellationRequested, "disconnect must cancel active training");
        }

        var fresh = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.LocalSgd, 0, Guid.NewGuid());
        await TrainAsync(_source, fresh, 0, 2, limit.Token, epochs: 1, pool: pool);
        using var expiration = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (pool.Expirations == 0) await Task.Delay(25, expiration.Token);
        await TrainAsync(_source, fresh, 0, 2, limit.Token, epochs: 1, pool: pool);
        Check(pool.ProcessStarts == 4, "expired native worker must not be handed to the next assignment");
        pool.Dispose();
        await ThrowsAsync<ObjectDisposedException>(() =>
            TrainAsync(_source, null, 0, 1, limit.Token, epochs: 1, pool: pool));
        Console.WriteLine("PASS provider disconnect during cached and one-shot calculations, idle profile expiry and shutdown");
    }

    private async Task VerifyCacheLifetimeAsync(CancellationToken token)
    {
        var round = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.LocalSgd, 0, Guid.NewGuid());
        var idle = TimeSpan.FromSeconds(45);
        const long memory = 16L * 1024 * 1024;
        using var pool = new TrainingWorkerPool(idle, memory);
        var first = await TrainAsync(_source, round, 0, 2, token, epochs: 1, pool: pool);
        var replay = await TrainAsync(_source, round, 0, 2, token, epochs: 1, pool: pool);
        Check(first.Checkpoint.AsSpan().SequenceEqual(replay.Checkpoint) && pool.ProcessStarts == 1,
            "a retry must restore its seed without applying a previous update twice");
        var unrelated = round with { TaskId = Guid.NewGuid() };
        await TrainAsync(_source, unrelated, 0, 2, token, epochs: 1, pool: pool);
        Check(pool.ProcessStarts == 2, "native session scope must not cross tasks");
        pool.Release();
        await TrainAsync(_source, unrelated, 0, 2, token, epochs: 1, pool: pool);
        Check(pool.ProcessStarts == 3, "releasing the session must force a cold start");

        using var expired = new TrainingWorkerPool(idle, memory, TimeSpan.FromMilliseconds(1));
        try
        {
            await TrainAsync(_source, round, 0, 2, token, epochs: 1, pool: expired);
            throw new InvalidDataException("A fresh worker should not start inside a 1 ms deadline.");
        }
        catch (InvalidOperationException failure) when (failure.Message.Contains("acknowledge", StringComparison.Ordinal))
        {
            Console.WriteLine("PASS task isolation, idempotent retry, explicit cache eviction and worker startup deadline");
        }
    }

    private async Task<TrainingCheckpoint> TrainAsync(byte[] checkpoint, TrainingRoundDto? round, int shardIndex,
        int shardCount, CancellationToken token, int epochs = 3, int batch = 0, int accumulation = 1, bool withEval = true,
        float[]? labels = null, Action? onProgress = null, TrainingWorkerPool? pool = null, byte[]? basis = null)
    {
        var progress = 0;
        var result = await TrainingWorkerClient.TrainAsync(_model, _optimizer, checkpoint, withEval ? _eval : [],
            [Tensor("features", _inputs)], [Tensor("target", labels ?? _labels)], epochs,
            batch, accumulation, shardIndex, shardCount, 0.1m, round, (value, _) =>
            {
                Check(value > progress && value <= 90, "monotonic progress");
                progress = value;
                onProgress?.Invoke();
                return Task.CompletedTask;
            }, token, pool, (_, _) => Task.FromResult(basis ?? _source));
        Check(progress == 90, "worker progress before upload");
        return result;
    }

    private static NamedOnnxValue Tensor(string name, float[] values) =>
        NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(values, [values.Length, 1]));

    internal static SubtaskDto.ExecutionSpecDto Aggregation(TrainingRoundDto round, TrainingCheckpoint[] workers,
        int? configured = null) =>
        new()
        {
            RunMode = "training-aggregate",
            CheckpointUrl = "source",
            CheckpointShardUrls = workers.Select((_, index) => index.ToString()).ToArray(),
            TrainingRound = round with
            {
                Workers = workers.Select(x => x.Report).ToArray(), ExpectedSamples = workers[0].Report.TotalSampleCount,
                BaseCheckpoint = round.BaseCheckpoint ?? (workers[0].Report.ReusableBaseBytes > 0
                    ? new TrainingBaseCheckpoint("basis", workers[0].Report.SourceSha256, workers[0].Report.ReusableBaseBytes)
                    : null)
            },
            TrainConfig = new SubtaskDto.ExecutionSpecDto.TrainConfigDto
            {
                Epochs = round.TotalEpochs,
                LearningRate = 0.1m,
                BatchSize = round.GlobalBatchSize ?? 0,
                Distributed = new DistributedTrainingOptionsDto
                {
                    Enabled = true,
                    WorkerCount = configured ?? workers.Length,
                    AggregationStrategy = round.IsSynchronous ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd,
                    LocalEpochs = round.LocalEpochs
                }
            }
        };

    private Task<TrainingCheckpoint> AggregateAsync(byte[] source, TrainingCheckpoint[] workers,
        SubtaskDto.ExecutionSpecDto spec, CancellationToken token, TrainingWorkerPool? pool = null) =>
        TrainingWorkerClient.AggregateAsync(_model, _optimizer, spec,
            (name, _) => Task.FromResult(name switch
            {
                "source" => source,
                "basis" => _source,
                _ => workers[int.Parse(name)].Checkpoint
            }), null, token, pool);

    private static async Task ThrowsAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    internal static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void Near(double expected, double actual, double epsilon, string description) =>
        Check(double.IsFinite(actual) && Math.Abs(expected - actual) <= epsilon,
            $"{description}: expected {expected:G9}, observed {actual:G9}");
}
