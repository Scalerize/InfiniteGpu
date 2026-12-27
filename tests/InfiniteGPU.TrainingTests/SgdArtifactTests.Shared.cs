using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Training;
using InfiniteGPU.Training;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using static InfiniteGPU.TrainingTests.TrainingSuite;

namespace InfiniteGPU.TrainingTests;

internal static partial class SgdArtifactTests
{
    private static async Task VerifySharedAsync(SgdFixture data, TrainingClients clients, CancellationToken token)
    {
        const int epochs = 2, batch = 3, configured = 2;
        var shared = TrainingFeedPlan.SharedNames(data.Training, data.Inputs, data.Targets, token);
        Check(shared.SetEquals(["bias", "gain", "context"]), "The batch size and the bias length coincide.");
        var local = TrainingShardPlanner.FirstRound(epochs, epochs);
        var round = TrainingShardPlanner.FirstRound(epochs, 1, TrainingShardPlanner.SynchronousSgd, batch, clients.TaskId);
        VerifyStaging(data, round, shared, token);
        if (data.Name == "sgd-shared")
        {
            await VerifyForgedRoleAsync(data, shared, token);
            await VerifyReservationAsync(data, shared, token);
        }

        var mono = await Train(data.Initial, local, 0, 1);
        Check(mono.Report.BatchCount == 4 && mono.Report.OptimizerSteps == 4, "Expected two epochs of 3+1.");
        var source = data.Initial;
        int seen = 0;
        while (true)
        {
            int active = TrainingShardPlanner.ActiveWorkers(round, configured);
            Check(active == (round.BatchOffset == 0 ? 2 : 1), "Partial window worker count.");
            var parts = new TrainingCheckpoint[active];
            for (int i = 0; i < active; i++) parts[i] = await Train(source, round, i, active);
            var spec = Aggregation(round, parts, configured);
            var update = await TrainingWorkerClient.AggregateAsync(data.Training, data.Optimizer, spec,
                (key, _) => Task.FromResult(key switch
                {
                    "source" => source,
                    "basis" => data.Initial,
                    _ => parts[int.Parse(key)].Checkpoint
                }), null, token, clients[0]);
            seen += update.Report.SampleCount;
            Check(update.Report.BatchCount == 1 && update.Report.OptimizerSteps == 1, "One global update per window.");
            source = update.Checkpoint;
            if (spec.TrainingRound!.IsFinal) break;
            round = TrainingShardPlanner.NextRound(spec.TrainingRound!, update.Report);
        }
        Check(seen == 8 && round.Index == 3, "A shared argument counted as an example.");
        var expected = await Train(mono.Checkpoint, local, 0, 1);
        var actual = await Train(source, local, 0, 1);
        Near(expected.Report.MeanLoss, actual.Report.MeanLoss, 2e-5, "Partial windows after resume");
        Console.WriteLine($"PASS {data.Name} shared arguments, 2 epochs of 3+1, 2→1 workers, " +
            $"4 updates and restart loss {actual.Report.MeanLoss:G8}.");

        Task<TrainingCheckpoint> Train(byte[] current, TrainingRoundDto plan, int index, int count) =>
            TrainingWorkerClient.TrainAsync(data.Training, data.Optimizer, current, [], data.Inputs, data.Targets,
                plan.TotalEpochs, batch, 1, index, count, .1m, plan, null, token, clients[index], (_, _) => Task.FromResult(data.Initial));
    }

    private static void VerifyStaging(SgdFixture data, TrainingRoundDto round, IReadOnlySet<string> shared,
        CancellationToken token)
    {
        var graph = data.Descriptor.GraphSha256;
        var a = TrainingTensorWriter.Write(null, graph, data.Inputs, data.Targets, round, 0, 2, token, shared);
        var b = TrainingTensorWriter.Write(null, graph, data.Inputs.Reverse().ToArray(), data.Targets, round, 1, 2, token, shared);
        Check(a.TotalSamples == 4 && b.TotalSamples == 4 && a.WorkloadSha256 == b.WorkloadSha256,
            "Each worker must bind all shared values to the same dataset.");
        Check(a.Tensors.Single(t => t.Name == "gain") is { Shared: true, Dimensions.Length: 0 } &&
            b.Tensors.Single(t => t.Name == "bias") is { Shared: true, Dimensions: [4] } &&
            a.Tensors.Single(t => t.Name == "context") is { Shared: true, Dimensions: [1, 4] } &&
            a.Tensors.Single(t => t.Name == "x") is { Shared: false, Dimensions: [1, 4] } &&
            b.Tensors.Single(t => t.Name == "x") is { Shared: false, Dimensions: [2, 4] },
            "A shared feed was sliced or a sample axis was replicated.");
        var changed = data.Inputs.Select(input => input.Name != "gain" ? input :
            NamedOnnxValue.CreateFromTensor("gain", new DenseTensor<float>(
                new[] { input.AsTensor<float>().GetValue(0) + 1 }, Array.Empty<int>()))).ToArray();
        Check(a.WorkloadSha256 != TrainingTensorWriter.Write(null, graph, changed, data.Targets, round, 0, 2, token, shared)
            .WorkloadSha256, "Changing a shared scalar must invalidate a resume.");
        var job = new TrainingJob(round, 0, 2, 4, 3, 1, .1m, data.Descriptor.CheckpointSha256,
            graph, a.WorkloadSha256, a.Tensors);
        var sum = ModelProto.Parser.ParseFrom(data.Training);
        sum.Graph.Node.Single(n => n.Output.FirstOrDefault() == sum.Graph.Output[0].Name).OpType = "ReduceSum";
        var mixed = ModelProto.Parser.ParseFrom(data.Training);
        var first = mixed.Graph.Node.First(n => n.Input.Contains("x"));
        first.Input[first.Input.IndexOf("x")] = "mixed";
        mixed.Graph.Node.Insert(0, new NodeProto { OpType = "ReduceMean", Input = { "x" }, Output = { "mean" } });
        mixed.Graph.Node.Insert(1, new NodeProto { OpType = "Add", Input = { "x", "mean" }, Output = { "mixed" } });
        foreach (var model in new[] { sum, mixed })
        {
            var bytes = model.ToByteArray();
            // The input planner only imposes a decomposition on row splits.
            TrainingFeedPlan.Verify(bytes, data.Inputs, data.Targets, job with { BatchSize = 0, ShardCount = 1 }, token);
            try { TrainingFeedPlan.Verify(bytes, data.Inputs, data.Targets, job, token); }
            catch (NotSupportedException) { continue; }
            throw new InvalidDataException("A coupled or non-mean objective was sliced.");
        }
    }

    private static async Task VerifyReservationAsync(SgdFixture data, IReadOnlySet<string> shared, CancellationToken token)
    {
        var round = TrainingShardPlanner.FirstRound(1, 1);
        var payload = new TrainingInputs(data.Training, data.Optimizer, null);
        var seed = payload.SetSource(data.Initial, null, [], round, null);
        var set = TrainingTensorWriter.Write(payload, payload.GraphSha256, data.Inputs, data.Targets,
            round, 0, 1, token, shared);
        // Declare 512 MiB of shared data beside a one-row batch. The real payload
        // remains tiny, so an unexpected transfer acknowledgement fails locally.
        const int bytes = 512 << 20;
        int index = Array.FindIndex(set.Tensors, t => t.Name == "bias");
        set.Tensors[index] = set.Tensors[index] with { Dimensions = [bytes / sizeof(float)] };
        var job = new TrainingJob(round, 0, 1, 4, 1, 1, .1m, seed, payload.GraphSha256, set.WorkloadSha256, set.Tensors);
        var command = payload.Request(job, false, null);
        command.InputBytes[TrainingFiles.FixedInputs + index] = bytes;
        using var worker = new TrainingProcess();
        try { await worker.ExecuteAsync(command, payload, null, token); }
        catch (InvalidOperationException failure) when (failure.Message.StartsWith("The training configuration", StringComparison.Ordinal))
        {
            Console.WriteLine("PASS reserved memory counts entire shared arguments before any payload transfer.");
            return;
        }
        throw new InvalidDataException("The worker acknowledged an oversized shared input.");
    }

    private static async Task VerifyForgedRoleAsync(SgdFixture data, IReadOnlySet<string> shared, CancellationToken token)
    {
        // Both tensors have a leading 4. The worker must check the graph even
        // if the number of bytes, shard size and frame version are consistent.
        var forged = shared.Where(name => name != "bias").ToHashSet(StringComparer.Ordinal);
        var round = TrainingShardPlanner.FirstRound(1, 1);
        var payload = new TrainingInputs(data.Training, data.Optimizer, null);
        var seed = payload.SetSource(data.Initial, null, [], round, null);
        var tensors = TrainingTensorWriter.Write(payload, payload.GraphSha256, data.Inputs, data.Targets,
            round, 0, 1, token, forged);
        var job = new TrainingJob(round, 0, 1, 4, 0, 1, .1m, seed, payload.GraphSha256, tensors.WorkloadSha256, tensors.Tensors);
        try
        {
            await TrainingWorkerPool.RunAsync(null, payload, job,
                data.Training.LongLength + data.Optimizer.LongLength + data.Initial.LongLength, null, token);
        }
        catch (InvalidOperationException failure) when (failure.Message.StartsWith("Invalid ONNX training artifact", StringComparison.Ordinal))
        {
            Console.WriteLine("PASS isolated worker rejects a forged shared input with matching dimensions.");
            return;
        }
        throw new InvalidDataException("The isolated worker accepted a forged training argument role.");
    }
}
