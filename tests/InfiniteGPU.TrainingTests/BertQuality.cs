using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.TrainingTests;

internal sealed partial class BertBenchmark
{
    private const double TargetLoss = 0.04;
    private const int EpochBudget = 16;

    private readonly record struct Configuration(int Workers, int Threads, int Interval, int Batch)
    {
        public string Name => $"{Workers}x{Threads}-L{Interval}-B{Batch}";
    }

    internal static async Task RunQualityAsync(string folder, string output, string[] arguments)
    {
        var repeats = arguments.Length > 0 ? int.Parse(arguments[0]) : 32;
        var trials = arguments.Length > 1 ? int.Parse(arguments[1]) : 1;
        if (arguments.Length > 2 || repeats is < 1 or > 256 || trials is < 1 or > 20)
            throw new ArgumentOutOfRangeException(nameof(arguments));
        var snapshots = Directory.CreateDirectory(output);
        var test = new BertBenchmark(folder, repeats, EpochBudget, localEpochs: 1);
        var previous = Environment.GetEnvironmentVariable(ThreadSetting);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(90));
        var token = limit.Token;
        try
        {
            Environment.SetEnvironmentVariable(ThreadSetting, "1");
            var baseline = await test.ProbeAsync(test._source, token);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                initialLoss = baseline, target = TargetLoss, maxEpochs = EpochBudget,
                selection = "first synchronized checkpoint with training MSE <= target, validation unseen"
            }));
            Configuration[] cases =
            [
                new(1, 1, 1, BatchSize), new(1, 4, 1, BatchSize),
                new(2, 1, 1, BatchSize), new(3, 1, 1, BatchSize), new(4, 1, 1, BatchSize),
                new(2, 1, 2, BatchSize), new(2, 1, 1, BatchSize / 2), new(4, 1, 1, BatchSize / 4)
            ];
            for (var trial = 0; trial < trials; ++trial)
            {
                for (var j = 0; j < cases.Length; ++j)
                {
                    var config = cases[(j + trial * 3) % cases.Length];
                    Environment.SetEnvironmentVariable(ThreadSetting, config.Threads.ToString());
                    await test.ReachThresholdAsync(config, trial, snapshots, token);
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ThreadSetting, previous);
        }
    }

    private async Task ReachThresholdAsync(Configuration config, int trial, DirectoryInfo destination, CancellationToken token)
    {
        var round = TrainingShardPlanner.FirstRound(config.Workers == 1 ? 1 : EpochBudget, config.Interval);
        var source = _source;
        var epochs = 0;
        var elapsed = TimeSpan.Zero;
        var probes = TimeSpan.Zero;
        long bytes = 0;
        double syncMilliseconds = 0;
        List<double> losses = [];
        while (epochs < EpochBudget)
        {
            var started = Stopwatch.GetTimestamp();
            var step = await TrainRoundAsync(source, config.Workers, round, config.Batch, token);
            elapsed += Stopwatch.GetElapsedTime(started);
            bytes += step.Traffic;
            syncMilliseconds += step.SyncMs;
            source = step.Output.Checkpoint;
            epochs += round.EpochCount;
            started = Stopwatch.GetTimestamp();
            losses.Add(await ProbeAsync(source, token));
            probes += Stopwatch.GetElapsedTime(started);
            if (losses[^1] <= TargetLoss || epochs >= EpochBudget) break;
            if (config.Workers > 1) round = TrainingShardPlanner.NextRound(round, step.Output.Report);
        }
        var file = $"quality-{trial}-{config.Name}.ckpt";
        await File.WriteAllBytesAsync(Path.Combine(destination.FullName, file), source, token);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            trial, checkpoint = file, workers = config.Workers, threads = config.Threads,
            batch = config.Batch, localEpochs = config.Interval, epochs, reached = losses[^1] <= TargetLoss,
            seconds = elapsed.TotalSeconds, secondsIncludingProbes = (elapsed + probes).TotalSeconds,
            barrierMilliseconds = syncMilliseconds, workerBytesToAggregator = bytes, losses
        }));
    }
}
