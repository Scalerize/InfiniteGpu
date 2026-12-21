using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Training;

namespace InfiniteGPU.TrainingTests;

/// <summary>Local multi-process benchmark. No synthetic network latency or external provider is included.</summary>
internal sealed partial class BertBenchmark
{
    private const int BatchSize = 16;
    private readonly decimal _learningRate;
    private const string ThreadSetting = "INFINITEGPU_Training__IntraOpThreads";
    private readonly byte[] _model;
    private readonly byte[] _optimizer;
    private readonly byte[] _source;
    private readonly byte[] _eval;
    private readonly NamedOnnxValue[] _features;
    private readonly NamedOnnxValue[] _labels;
    private readonly NamedOnnxValue[] _probeFeatures;
    private readonly NamedOnnxValue[] _probeLabels;
    private readonly int _samples;
    private readonly int _examples;
    private readonly int _epochs;
    private readonly int _localEpochs;

    private BertBenchmark(string directory, int repeats, int epochs, int localEpochs, int batch = BatchSize, decimal learningRate = .005m)
    {
        _learningRate = learningRate;
        _model = File.ReadAllBytes(Path.Combine(directory, "training_model.onnx"));
        _optimizer = File.ReadAllBytes(Path.Combine(directory, "optimizer_model.onnx"));
        _source = File.ReadAllBytes(Path.Combine(directory, "checkpoint"));
        _eval = File.ReadAllBytes(Path.Combine(directory, "eval_model.onnx"));
        using var description = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "benchmark.json")));
        var spec = description.RootElement;
        var length = spec.GetProperty("length").GetInt32();
        _examples = spec.GetProperty("sequences").GetInt32();
        _samples = checked(repeats * _examples);
        _epochs = epochs;
        _localEpochs = localEpochs;

        var ids = ReadTensor<long>(directory, "ids.bin", _examples * length);
        var mask = ReadTensor<long>(directory, "mask.bin", _examples * length);
        var labels = ReadTensor<float>(directory, "target.bin", _examples);
        _probeFeatures = [Tensor("input_ids", ids, _examples, length), Tensor("attention_mask", mask, _examples, length)];
        _probeLabels = [Tensor("target", labels, _examples, 1)];
        var indexes = Enumerable.Range(0, _samples).Select(i => i % _examples).ToArray();
        new Random(7).Shuffle(indexes);
        _features = [Tensor("input_ids", Repeat(ids, indexes, length), _samples, length),
            Tensor("attention_mask", Repeat(mask, indexes, length), _samples, length)];
        _labels = [Tensor("target", Repeat(labels, indexes, 1), _samples, 1)];
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            model = spec.GetProperty("model"), revision = spec.GetProperty("revision"),
            trainable = spec.GetProperty("trainable"), samples = _samples, distinctSequences = _examples,
            length, epochs, localEpochs, batch, learningRate,
            checkpointBytes = _source.Length, source = "local isolated processes, no WAN transfers"
        }));
    }

    private static T[] ReadTensor<T>(string directory, string file, int count) where T : unmanaged
    {
        var result = new T[count];
        using var stream = File.OpenRead(Path.Combine(directory, file));
        stream.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(result.AsSpan()));
        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected tensor dimensions.");
        return result;
    }

    private static T[] Repeat<T>(T[] data, int[] indexes, int width)
    {
        var repeated = new T[checked(indexes.Length * width)];
        for (var i = 0; i < indexes.Length; ++i)
            Array.Copy(data, indexes[i] * width, repeated, i * width, width);
        return repeated;
    }

    private static NamedOnnxValue Tensor<T>(string name, T[] data, int count, int width) =>
        NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, [count, width]));

    public static async Task RunAsync(string directory, string[] arguments)
    {
        var repeats = arguments.Length > 0 ? int.Parse(arguments[0]) : 4;
        var epochs = arguments.Length > 1 ? int.Parse(arguments[1]) : 2;
        var trials = arguments.Length > 2 ? int.Parse(arguments[2]) : 1;
        var localEpochs = arguments.Length > 3 ? int.Parse(arguments[3]) : epochs;
        var maxWorkers = arguments.Length > 4 ? int.Parse(arguments[4]) : 2;
        if (arguments.Length > 6 || repeats is < 1 or > 256 || epochs is < 1 or > 50 || trials is < 1 or > 20 ||
            localEpochs is < 1 or > 50 || maxWorkers is < 2 or > 4)
            throw new ArgumentOutOfRangeException(nameof(arguments));
        var output = arguments.Length > 5 ? Directory.CreateDirectory(arguments[5]) : null;
        var test = new BertBenchmark(directory, repeats, epochs, localEpochs);
        var previous = Environment.GetEnvironmentVariable(ThreadSetting);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(90));
        var token = timeout.Token;
        try
        {
            Environment.SetEnvironmentVariable(ThreadSetting, "1");
            var baseline = await test.ProbeAsync(test._source, token);
            Console.WriteLine(JsonSerializer.Serialize(new { initialLoss = baseline }));
            var configurations = new List<(int Workers, int Threads)> { (1, 1) };
            for (var workers = 2; workers <= maxWorkers; ++workers)
            {
                configurations.Add((workers, 1));
                configurations.Add((1, workers));
            }
            for (var trial = 0; trial < trials; ++trial)
            {
                for (var j = 0; j < configurations.Count; ++j)
                {
                    var (workers, threads) = configurations[(j + trial * (maxWorkers - 1)) % configurations.Count];
                    Environment.SetEnvironmentVariable(ThreadSetting, threads.ToString());
                    var started = Stopwatch.GetTimestamp();
                    var (checkpoint, transferBytes, trainMs, syncMs) = await test.TrainAsync(workers, token);
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    var final = await test.ProbeAsync(checkpoint.Checkpoint, token);
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        trial, workers, threads, seconds = elapsed.TotalSeconds,
                        samplesPerSecond = test._samples * test._epochs / elapsed.TotalSeconds,
                        workerMilliseconds = trainMs, barrierMilliseconds = syncMs,
                        lastRoundMeanLoss = checkpoint.Report.MeanLoss, postTrainingLoss = final,
                        workerBytesToAggregator = transferBytes, checkpointBytes = checkpoint.Checkpoint.Length,
                        encoding = checkpoint.Report.Encoding
                    }));
                    if (!double.IsFinite(final) || final >= baseline)
                        throw new Exception("Training did not decrease loss.");
                    if (trial == 0 && output is not null)
                    {
                        var filename = $"bert-{workers}x{threads}.ckpt";
                        await File.WriteAllBytesAsync(Path.Combine(output.FullName, filename), checkpoint.Checkpoint, token);
                    }
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ThreadSetting, previous);
        }
    }

    private async Task<double> ProbeAsync(byte[] checkpoint, CancellationToken token)
    {
        // A single full-batch TrainStep reports pre-update loss. Discard its checkpoint.
        var result = await TrainingWorkerClient.TrainAsync(_model, _optimizer, checkpoint, _eval,
            _probeFeatures, _probeLabels, 1, 0, 1, 0, 1, _learningRate, null, null, token);
        return result.Report.MeanLoss;
    }

    private async Task<(TrainingCheckpoint Output, long Traffic, double TrainMs, double SyncMs)> TrainAsync(int workers, CancellationToken token)
    {
        var round = TrainingShardPlanner.FirstRound(_epochs, workers == 1 ? _epochs : _localEpochs);
        var source = _source;
        long bytes = 0;
        double computation = 0, synchronization = 0;
        while (true)
        {
            var part = await TrainRoundAsync(source, workers, round, BatchSize, token);
            bytes += part.Traffic;
            computation += part.TrainMs;
            synchronization += part.SyncMs;
            if (round.IsFinal) return (part.Output, bytes, computation, synchronization);
            round = TrainingShardPlanner.NextRound(round, part.Output.Report);
            source = part.Output.Checkpoint;
        }
    }

    private async Task<(TrainingCheckpoint Output, long Traffic, double TrainMs, double SyncMs)> TrainRoundAsync(
        byte[] source, int workers, TrainingRoundDto round, int batch, CancellationToken token,
        int? configured = null, TrainingClients? clients = null)
    {
        var started = Stopwatch.GetTimestamp();
        var parts = await Task.WhenAll(Enumerable.Range(0, workers).Select(rank =>
            TrainingWorkerClient.TrainAsync(_model, _optimizer, source, _eval,
                _features, _labels, round.TotalEpochs, batch, 1, rank, workers, _learningRate,
                round, null, token, clients?[rank], (_, _) => Task.FromResult(_source))));
        var computation = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (workers == 1 && !round.IsSynchronous) return (parts[0], 0, computation, 0);

        var bytes = parts.Sum(part => part.Checkpoint.LongLength);
        var spec = new SubtaskDto.ExecutionSpecDto
        {
            RunMode = "training-aggregate", CheckpointUrl = "source",
            CheckpointShardUrls = parts.Select((_, index) => index.ToString()).ToArray(),
            TrainingRound = round with { Workers = parts.Select(worker => worker.Report).ToArray(), ExpectedSamples = _samples },
            TrainConfig = new SubtaskDto.ExecutionSpecDto.TrainConfigDto
            {
                Epochs = round.TotalEpochs, BatchSize = batch, LearningRate = _learningRate,
                Distributed = new DistributedTrainingOptionsDto
                {
                    Enabled = true, WorkerCount = configured ?? workers, LocalEpochs = round.LocalEpochs,
                    AggregationStrategy = round.IsSynchronous ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd
                }
            }
        };
        started = Stopwatch.GetTimestamp();
        var aggregate = await TrainingWorkerClient.AggregateAsync(_model, _optimizer, spec,
            (key, _) => Task.FromResult(key switch
            {
                "source" => source,
                "basis" => _source,
                _ => parts[int.Parse(key)].Checkpoint
            }),
            null, token, clients?[0]);
        return (aggregate, bytes, computation, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
}
