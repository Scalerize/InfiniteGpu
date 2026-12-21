using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.TrainingTests;

internal sealed partial class BertBenchmark
{
    private TrainingBaseCheckpoint BaseCheckpoint() =>
        new("basis", Convert.ToHexString(SHA256.HashData(_source)), _source.LongLength);

    internal static async Task RunWarmAsync(string source, string destination, string[] arguments)
    {
        var trials = arguments.Length > 0 ? int.Parse(arguments[0]) : 3;
        var repeats = arguments.Length > 1 ? int.Parse(arguments[1]) : 32;
        if (arguments.Length > 2 || trials is < 1 or > 20 || repeats is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(arguments));
        var test = new BertBenchmark(source, repeats, 4, 1);
        Directory.CreateDirectory(destination);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(90));
        var token = limit.Token;
        var previous = Environment.GetEnvironmentVariable(ThreadSetting);
        try
        {
            Environment.SetEnvironmentVariable(ThreadSetting, "1");
            var initialLoss = await test.ProbeAsync(test._source, token);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                initialLoss, target = TargetLoss, strategy = TrainingShardPlanner.LocalSgd,
                description = "Fixed 4 epochs, one cold start per client, 16 samples across all workers per local update."
            }));
            (Configuration Config, bool Reuse)[] cases =
            [
                (new(1, 1, 4, 16), false), (new(1, 4, 4, 16), false),
                (new(2, 1, 1, 8), false), (new(2, 1, 1, 8), true),
                (new(4, 1, 1, 4), false), (new(4, 1, 1, 4), true),
                (new(2, 1, 2, 8), true), (new(4, 1, 2, 4), true)
            ];
            for (var trial = 0; trial < trials; ++trial)
            {
                for (var j = 0; j < cases.Length; ++j)
                {
                    var (config, warm) = cases[(j + trial * 3) % cases.Length];
                    Environment.SetEnvironmentVariable(ThreadSetting, config.Threads.ToString());
                    await test.RunFixedAsync(destination, config, warm, trial, token);
                }
            }
        }
        finally { Environment.SetEnvironmentVariable(ThreadSetting, previous); }
    }

    private async Task RunFixedAsync(string destination, Configuration config, bool warm, int trial, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        using var clients = warm ? new TrainingClients(config.Workers) : null;
        var round = TrainingShardPlanner.FirstRound(_epochs, config.Interval) with
        {
            TaskId = clients?.TaskId,
            BaseCheckpoint = warm ? BaseCheckpoint() : null
        };
        long contributionBytes = 0, intermediateBytes = 0;
        var source = _source;
        var synchronization = 0d;
        while (true)
        {
            var step = await TrainRoundAsync(source, config.Workers, round, config.Batch, token, clients: clients);
            source = step.Output.Checkpoint;
            synchronization += step.SyncMs;
            contributionBytes += step.Traffic;
            if (round.IsFinal)
            {
                if (step.Output.Report.Encoding != TrainingCheckpointEncoding.Complete)
                    throw new InvalidDataException("A final checkpoint must be a complete ONNX checkpoint.");
                break;
            }
            intermediateBytes += source.Length;
            round = TrainingShardPlanner.NextRound(round, step.Output.Report);
        }
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var loss = await ProbeAsync(source, token);
        var file = $"fixed-{trial}-{config.Name}-{(warm ? "warm" : "cold")}.ckpt";
        await File.WriteAllBytesAsync(Path.Combine(destination, file), source, token);
        var steps = (config.Workers == 1 ? 1 : (config.Workers + 1) * (round.Index + 1));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            trial, checkpoint = file, workers = config.Workers, threads = config.Threads, warm,
            batch = config.Batch, localEpochs = config.Interval, epochs = _epochs, seconds = elapsed,
            samplesPerSecond = _samples * _epochs / elapsed, postTrainingLoss = loss, reached = loss <= TargetLoss,
            processStarts = clients?.Starts ?? steps, sessionReuses = clients?.Reuses ?? 0,
            barrierMilliseconds = synchronization, workerBytesToAggregator = contributionBytes,
            intermediateCheckpointBytes = intermediateBytes, checkpointBytes = source.Length
        }));
        if (warm && clients!.Reuses + clients.Starts != steps)
            throw new InvalidDataException("Expected a single reusable session per provider.");
    }
}
