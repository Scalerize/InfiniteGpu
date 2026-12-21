using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.TrainingTests;

internal sealed partial class BertBenchmark
{
    internal static async Task RunSynchronousAsync(string source, string destination, bool warm)
    {
        const int epochs = 2, workers = 3, batch = 21;
        var test = new BertBenchmark(source, 1, epochs, 1, batch, learningRate: .001m);
        Directory.CreateDirectory(destination);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = limit.Token;
        var previous = Environment.GetEnvironmentVariable(ThreadSetting);
        try
        {
            Environment.SetEnvironmentVariable(ThreadSetting, "1");
            var initialLoss = await test.ProbeAsync(test._source, token);
            Console.WriteLine(JsonSerializer.Serialize(new { initialLoss, strategy = TrainingShardPlanner.SynchronousSgd, warm }));
            var started = Stopwatch.GetTimestamp();
            var single = await test.TrainRoundAsync(test._source, 1, TrainingShardPlanner.FirstRound(epochs, epochs), batch, token);
            var baselineDuration = Stopwatch.GetElapsedTime(started).TotalSeconds;
            var baselineLoss = await test.ProbeAsync(single.Output.Checkpoint, token);
            await File.WriteAllBytesAsync(Path.Combine(destination, "strict-mono.ckpt"), single.Output.Checkpoint, token);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                checkpoint = "strict-mono.ckpt", workers = 1, batch, epochs, seconds = baselineDuration,
                steps = single.Output.Report.OptimizerSteps, meanLoss = single.Output.Report.MeanLoss, postTrainingLoss = baselineLoss
            }));

            using var clients = warm ? new TrainingClients(workers) : null;
            var round = TrainingShardPlanner.FirstRound(epochs, 1, TrainingShardPlanner.SynchronousSgd, batch) with
            {
                TaskId = clients?.TaskId,
                BaseCheckpoint = warm ? test.BaseCheckpoint() : null,
                ExpectedSamples = test._samples
            };
            var model = test._source;
            var seen = 0;
            double sum = 0;
            List<int> cohortSizes = [];
            started = Stopwatch.GetTimestamp();
            while (true)
            {
                var count = TrainingShardPlanner.ActiveWorkers(round, workers);
                cohortSizes.Add(count);
                var result = await test.TrainRoundAsync(model, count, round, batch, token, workers, clients);
                var report = result.Output.Report;
                sum += report.MeanLoss * report.SampleCount;
                seen += report.SampleCount;
                model = result.Output.Checkpoint;
                if (round.IsFinal) break;
                round = TrainingShardPlanner.NextRound(round, report);
            }
            var duration = Stopwatch.GetElapsedTime(started).TotalSeconds;
            var distributedLoss = await test.ProbeAsync(model, token);
            await File.WriteAllBytesAsync(Path.Combine(destination, "strict-distributed.ckpt"), model, token);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                checkpoint = "strict-distributed.ckpt", workers, batch, epochs, cohortSizes, seconds = duration,
                steps = cohortSizes.Count, meanLoss = sum / seen, postTrainingLoss = distributedLoss,
                processStarts = clients?.Starts ?? cohortSizes.Sum() + cohortSizes.Count, sessionReuses = clients?.Reuses ?? 0
            }));
            if (seen != test._samples * epochs || cohortSizes.Count != single.Output.Report.OptimizerSteps ||
                Math.Abs(sum / seen - single.Output.Report.MeanLoss) > 1e-5 ||
                Math.Abs(distributedLoss - baselineLoss) > 1e-5)
                throw new InvalidDataException("BERT synchronous SGD does not match the single-process reference.");
            if (!(distributedLoss < initialLoss))
                throw new InvalidDataException("The selected learning rate did not lower BERT loss.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ThreadSetting, previous);
        }
    }
}
