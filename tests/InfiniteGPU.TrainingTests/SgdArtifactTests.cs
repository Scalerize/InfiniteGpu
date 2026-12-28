using System.Runtime.InteropServices;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Training;
using Microsoft.ML.OnnxRuntime;
using static InfiniteGPU.TrainingTests.TrainingSuite;

namespace InfiniteGPU.TrainingTests;

internal static partial class SgdArtifactTests
{
    internal static async Task VerifyAsync(string fixtures, bool compile = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        using var clients = new TrainingClients(3);
        var directories = File.Exists(Path.Combine(fixtures, "out", "manifest.json")) ? [fixtures] :
            Directory.EnumerateDirectories(fixtures, "sgd-*").Order(StringComparer.Ordinal).ToArray();
        Check(directories.Length > 0, "No local SGD fixtures were supplied.");
        bool validated = false;
        foreach (var directory in directories)
        {
            Console.WriteLine($"Preparing {Path.GetFileName(directory)} ({(compile ? "C# compiler" : "prebuilt")}).");
            var fixture = new SgdFixture(directory, compile: compile);
            if (fixture.UpdateOnly)
            {
                await fixture.RefuseDirectTrainingAsync(limit.Token);
                Console.WriteLine($"PASS {fixture.Name} private optimizer rejects direct training.");
                continue;
            }
            Console.WriteLine($"Testing {fixture.Name}, {fixture.Inputs.Length} inputs, {fixture.Targets.Length} targets.");
            await VerifyAsync(fixture, clients, limit.Token);
            if (fixture.Name is "sgd-shared" or "sgd-shared-scalar")
                await VerifySharedAsync(fixture, clients, limit.Token);
            if (!validated && fixture.Inputs.Length == 1 && fixture.Targets.Length == 1)
            {
                await VerifyRejectionsAsync(fixture, limit.Token);
                validated = true;
            }
        }
        Console.WriteLine($"PASS {directories.Length} SGD programs, {clients.Starts} isolated workers and {clients.Reuses} reused sessions.");
    }

    private static async Task VerifyAsync(SgdFixture data, TrainingClients clients, CancellationToken token)
    {
        const decimal rate = .1m;
        const int epochs = 3;
        const double tolerance = 2e-5;
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        using var session = new InferenceSession(data.Graph, options);
        var baseline = data.Evaluate(session);
        foreach (var (name, expected) in data.Expected)
            Compare(expected, baseline[name], tolerance, $"PyTorch {name}");

        var local = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.LocalSgd, 0, clients.TaskId);
        var mono = await Train(data.Initial, local, 0, 1);
        Near(data.Expected[data.Loss].Single(), mono.Report.MeanLoss, tolerance, "Single worker loss");
        var accumulated = new List<TrainingCheckpoint>();
        foreach (int batch in new[] { 2, 3 })
        {
            var result = await TrainingWorkerClient.TrainAsync(data.Training, data.Optimizer, data.Initial, [],
                data.Inputs, data.Targets, 1, batch, 2, 0, 1, rate, local, null, token, clients[0]);
            Check(result.Report.BatchCount == 2 && result.Report.OptimizerSteps == 1, "One accumulated update.");
            Near(data.Expected[data.Loss].Single(), result.Report.MeanLoss, tolerance, "Accumulated loss");
            accumulated.Add(result);
        }
        var round = TrainingShardPlanner.FirstRound(epochs, 1, TrainingShardPlanner.SynchronousSgd, 0, clients.TaskId);
        var source = data.Initial;
        double maxWeightError = 0;
        for (int step = 0; step < epochs; ++step)
        {
            // Derive the first update from PyTorch itself. Subsequent reference updates use
            // the independent pure-gradient graph with the trainable initializers overridden.
            var expected = step == 0 ? data.Expected : data.Evaluate(session);
            if (step > 0)
            {
                mono = await Train(mono.Checkpoint, local, 0, 1);
                Near(expected[data.Loss].Single(), mono.Report.MeanLoss, tolerance, "Restart from full checkpoint");
                if (step == 1)
                    foreach (var result in accumulated)
                    {
                        var after = await Train(result.Checkpoint, local, 0, 1);
                        Near(expected[data.Loss].Single(), after.Report.MeanLoss, tolerance, "Accumulated gradient update");
                    }
            }
            int ranks = step == 0 ? 3 : 2;
            var parts = new TrainingCheckpoint[ranks];
            for (int i = 0; i < ranks; ++i) parts[i] = await Train(source, round, i, ranks);
            var spec = Aggregation(round, parts);
            var aggregate = await TrainingWorkerClient.AggregateAsync(data.Training, data.Optimizer, spec,
                (key, _) => Task.FromResult(key switch
                {
                    "source" => source,
                    "basis" => data.Initial,
                    _ => parts[int.Parse(key)].Checkpoint
                }), null, token, clients[0]);
            Near(expected[data.Loss].Single(), aggregate.Report.MeanLoss, tolerance, "Weighted shard loss");
            Check(aggregate.Report.OptimizerSteps == 1 && aggregate.Report.BatchCount == 1 &&
                aggregate.Report.SampleCount == parts.Sum(x => x.Report.SampleCount), "One global update across all samples.");
            foreach (var p in data.Parameters)
            {
                var gradient = expected[p.Gradient];
                Check(p.Values.Length == gradient.Length, "Gradient dimensions must match the trainable parameter.");
                for (int i = 0; i < gradient.Length; ++i) p.Values[i] -= (float)rate * gradient[i];
            }

            source = aggregate.Checkpoint;
            if (step == epochs - 1)
            {
                Check(aggregate.Report.Encoding == TrainingCheckpointEncoding.Complete, "Expected a native checkpoint.");
                break;
            }
            Check(aggregate.Report.Encoding == TrainingCheckpointEncoding.GlobalParameters, "Expected a compact global update.");
            var updated = MemoryMarshal.Cast<byte, float>(source.AsSpan(TrainingCheckpointEncoding.HeaderBytes)).ToArray();
            var values = data.Parameters.SelectMany(p => p.Values).ToArray();
            maxWeightError = Math.Max(maxWeightError, Compare(values, updated, tolerance, "Global parameter"));
            round = TrainingShardPlanner.NextRound(spec.TrainingRound!, aggregate.Report);
        }
        var resumed = await Train(source, local, 0, 1);
        Near(data.Evaluate(session)[data.Loss].Single(), resumed.Report.MeanLoss, tolerance, "Final checkpoint restart");
        Console.WriteLine($"PASS {data.Name} 3→2 ranks, PyTorch loss {data.Expected[data.Loss].Single():G8}, " +
            $"max weight error {maxWeightError:E3}, resumed loss {resumed.Report.MeanLoss:G8}.");

        Task<TrainingCheckpoint> Train(byte[] current, TrainingRoundDto plan, int rank, int count) =>
            TrainingWorkerClient.TrainAsync(data.Training, data.Optimizer, current, [], data.Inputs, data.Targets,
                plan.TotalEpochs, 0, 1, rank, count, rate, plan, null, token, clients[rank], (_, _) => Task.FromResult(data.Initial));
    }

    private static double Compare(float[] expected, float[] actual, double epsilon, string name)
    {
        Check(expected.Length == actual.Length, $"Unexpected length for {name}.");
        double error = 0;
        for (int i = 0; i < expected.Length; ++i)
        {
            Near(expected[i], actual[i], epsilon, $"{name}[{i}]");
            error = Math.Max(error, Math.Abs(expected[i] - actual[i]));
        }
        return error;
    }
}
