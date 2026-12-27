using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Desktop.Services.Training;
using Microsoft.ML.OnnxRuntime;
using static InfiniteGPU.TrainingTests.TrainingSuite;

namespace InfiniteGPU.TrainingTests;

internal static class SgdPlanTests
{
    internal static async Task VerifyAsync(string fixtures)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var directories = File.Exists(Path.Combine(fixtures, "out", "manifest.json")) ? [fixtures] :
            Directory.EnumerateDirectories(fixtures).Where(path =>
                Path.GetFileName(path) is "paired-onnx" or "paired-transformers" ||
                Path.GetFileName(path).StartsWith("sgd-", StringComparison.Ordinal) &&
                    (path.EndsWith("-v3", StringComparison.Ordinal) || File.Exists(Path.Combine(path, "steps.json"))))
                .Order(StringComparer.Ordinal).ToArray();
        Check(directories.Length > 0, "No local SGD plans were supplied.");
        foreach (string directory in directories)
            await ExerciseAsync(new SgdFixture(directory), limit.Token);
    }

    private static async Task ExerciseAsync(SgdFixture data, CancellationToken token)
    {
        const decimal rate = .02m;
        const double tolerance = 2e-5;
        using var clients = new TrainingClients(2);
        var parser = new OnnxParsingService();
        var compiler = new OnnxModelCompilerService(parser, new OnnxPartitionerService(parser, new OnnxSizeService()));
        var feeds = data.Inputs.Concat(data.Targets).ToArray();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        using var reference = new InferenceSession(data.Graph, options);
        var spec = data.Descriptor;
        var round = TrainingShardPlanner.FirstRound(4, 1, TrainingShardPlanner.SynchronousSgd, 0, clients.TaskId) with
        {
            BaseCheckpoint = new TrainingBaseCheckpoint("initial", spec.CheckpointSha256, spec.CheckpointBytes),
            ExpectedSourceSha256 = spec.CheckpointSha256
        };
        byte[] source = data.Initial;
        float[]? finalParameters = null;
        double maxWeightError = 0;
        var stages = new List<int>();
        for (int step = 0; step < round.TotalEpochs; step++)
        {
            var assignment = spec with { TensorParallel = step is 1 or 2 };
            var program = new CapturedSgdProgram(assignment, round, data.ManifestBytes, data.Graph, source, token);
            var dataset = TrainingTensorWriter.Write(null, spec.ManifestSha256, feeds, [], round, 0, 1, token, program.SharedInputs);
            if (step > 0)
                Check(round.ExpectedWorkloadSha256 == dataset.WorkloadSha256, "The same data must survive replanning.");
            round = round with { ExpectedSamples = dataset.TotalSamples, ExpectedWorkloadSha256 = dataset.WorkloadSha256 };
            int count = step == 0 ? 3 : 2;
            var plan = compiler.CompileSource(program.Freeze(), feeds, 64 << 20, null, count,
                token, 1, null, null, tensorParallel: assignment.TensorParallel).ToArray();
            stages.Add(plan.Length);
            Check(plan.Count(p => p.IsTerminal) == 1 && plan[^1].IsTerminal, "The optimizer needs exactly one terminal.");
            if (assignment.TensorParallel)
                Check(plan.Any(stage => stage.PredecessorIndices.Count >= count), "No projection rendezvous.");
            var outputs = Execute(plan, feeds, options, token);
            var (loss, gradients) = program.ReadOutputs(outputs);
            var expected = step == 0 ? data.Expected : data.Evaluate(reference);
            Near(expected[data.Loss].Single(), loss, tolerance, "Backward program loss");
            if (data.Reference.Length > 0)
            {
                Check(data.Reference.Length >= round.TotalEpochs, "Incomplete PyTorch step reference.");
                var pytorch = data.Reference[step];
                Near(pytorch.Loss, loss, tolerance, "PyTorch loss");
                VerifyVector(pytorch.Before, data.Parameters.SelectMany(p => p.Values), "PyTorch parameter");
                VerifyVector(pytorch.Gradients, gradients.SelectMany(g => g.Values), "PyTorch gradient");
            }
            if (step == 0)
            {
                Reject(() => program.ReadOutputs(outputs.Skip(1).ToArray()));
                Reject(() => program.ReadOutputs(outputs.Append(outputs[0]).ToArray()));
                Reject(() => program.ReadOutputs(outputs.Select(o => o.Name == spec.Gradients[0] ?
                    o with { Dimensions = [int.MaxValue] } : o).ToArray()));
                if (data.Name == "sgd-ordered")
                    await RejectBadGradientsAsync(data, program, round, loss, gradients, token);
            }
            if (step == 1)
            {
                Reject(() => new CapturedSgdProgram(assignment, round, data.ManifestBytes, data.Graph, data.Initial, token));
                Reject(() => new CapturedSgdProgram(assignment, round with { ParameterParentSha256 = new string('0', 64) },
                    data.ManifestBytes, data.Graph, source, token));
            }
            var update = await Update(clients[step < 2 ? 0 : 1]);
            if (step is 0 or 1)
            {
                // Simulate a lost acknowledgement. Another provider starts from the same
                // immutable source. Cover both the layer pass and the tensor pass.
                var retry = await Update(clients[1]);
                Check(update.Checkpoint.SequenceEqual(retry.Checkpoint), "A retry applied one update twice.");
                Check(update.Report.WorkloadSha256 == retry.Report.WorkloadSha256 &&
                    update.Report.SourceSha256 == retry.Report.SourceSha256 &&
                    update.Report.CheckpointSha256 == retry.Report.CheckpointSha256 &&
                    update.Report.OptimizerSteps == 1 && retry.Report.OptimizerSteps == 1,
                    "The retried update changed trajectory.");
            }
            TrainingBarrier.ValidateStep(round, update.Report);
            foreach (var p in data.Parameters)
            {
                var gradient = expected[p.Gradient];
                for (int i = 0; i < gradient.Length; i++) p.Values[i] -= (float)rate * gradient[i];
            }
            if (data.Reference.Length > 0)
                VerifyVector(data.Reference[step].After, data.Parameters.SelectMany(p => p.Values), "PyTorch parameter update");
            if (round.IsFinal && data.UpdateOnly)
            {
                finalParameters = MemoryMarshal.Cast<byte, float>(source.AsSpan(TrainingCheckpointEncoding.HeaderBytes)).ToArray();
                int index = 0;
                foreach (var gradient in gradients)
                foreach (float component in gradient.Values)
                    finalParameters[index++] -= (float)rate * component;
                Check(index == finalParameters.Length, "Incomplete final update.");
            }
            source = update.Checkpoint;
            if (round.IsFinal) break;
            var vector = MemoryMarshal.Cast<byte, float>(source.AsSpan(TrainingCheckpointEncoding.HeaderBytes)).ToArray();
            var weights = data.Parameters.SelectMany(p => p.Values).ToArray();
            if (data.Reference.Length > 0) VerifyVector(data.Reference[step].After, vector, "PyTorch update");
            Check(vector.Length == weights.Length, "Wrong trainable vector length.");
            for (int i = 0; i < vector.Length; ++i)
            {
                Near(weights[i], vector[i], tolerance, "Updated parameter");
                maxWeightError = Math.Max(maxWeightError, Math.Abs(weights[i] - vector[i]));
            }
            round = TrainingShardPlanner.NextRound(round, update.Report);

            Task<TrainingCheckpoint> Update(TrainingWorkerPool pool) => TrainingWorkerClient.ApplyStepAsync(
                data.Training, data.Optimizer, source, data.Initial, round, rate,
                program.ParameterSha256, loss, gradients, null, token, pool);
        }

        if (data.UpdateOnly)
        {
            await data.RefuseDirectTrainingAsync(token);
            var (exact, rows, workload) = (finalParameters!, round.ExpectedSamples, round.ExpectedWorkloadSha256);
            CompareLastUpdate(exact);
            var checksum = Convert.ToHexString(SHA256.HashData(source));
            var restart = TrainingShardPlanner.FirstRound(2, 1, TrainingShardPlanner.SynchronousSgd, 0, clients.TaskId) with
            {
                BaseCheckpoint = new TrainingBaseCheckpoint("new-basis", checksum, source.LongLength),
                ExpectedSourceSha256 = checksum, ExpectedSamples = rows, ExpectedWorkloadSha256 = workload
            };
            // A fresh optimizer process checks the exact final FP32 bit pattern of its
            // checkpoint. A zero gradient re-exports this state without another update.
            var zero = data.Parameters.Select(p =>
                (p.Name, p.Shape.Select(x => (long)x).ToArray(), new float[p.Values.Length])).ToArray();
            var digest = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(exact.AsSpan())));
            var recovered = await TrainingWorkerClient.ApplyStepAsync(data.Training, data.Optimizer, source, source,
                restart, rate, digest, 0, zero, null, token);
            TrainingBarrier.ValidateStep(restart, recovered.Report);
            var vector = MemoryMarshal.Cast<byte, float>(recovered.Checkpoint.AsSpan(TrainingCheckpointEncoding.HeaderBytes));
            Check(vector.SequenceEqual(exact), "The application-only optimizer changed the committed parameters.");
            Console.WriteLine($"PASS {data.Name} stages {string.Join("→", stages)}, max weight error {maxWeightError:E3}, " +
                "private frozen inputs, retry, migration, exact checkpoint restart and refusal of direct training.");
            return;
        }

        void CompareLastUpdate(float[] vector)
        {
            VerifyVector(data.Parameters.SelectMany(p => p.Values).ToArray(), vector, "Last update");
            if (data.Reference.Length > 0) VerifyVector(data.Reference[^1].After, vector, "Final PyTorch update");
        }

        var local = TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.SynchronousSgd, 0);
        var resumed = await TrainingWorkerClient.TrainAsync(data.Training, data.Optimizer, source, [],
            data.Inputs, data.Targets, 1, 0, 1, 0, 1, rate, local, null, token);
        var next = data.Evaluate(reference);
        Near(next[data.Loss].Single(), resumed.Report.MeanLoss, tolerance, "Final ORT checkpoint restart");
        var restarted = MemoryMarshal.Cast<byte, float>(resumed.Checkpoint.AsSpan(TrainingCheckpointEncoding.HeaderBytes)).ToArray();
        VerifyVector(data.Parameters.SelectMany(p => p.Values.Select((v, i) => v - (float)rate * next[p.Gradient][i])).ToArray(),
            restarted, "Native restart weights");
        Console.WriteLine($"PASS {data.Name} stages {string.Join("→", stages)}, max weight error {maxWeightError:E3}, " +
            $"layer and tensor retries, migration and native resume {resumed.Report.MeanLoss:G8}.");

        static void VerifyVector(float[] expected, IEnumerable<float> actual, string label)
        {
            int i = 0;
            foreach (float value in actual) Near(expected[i++], value, tolerance, label);
            Check(i == expected.Length, $"Unexpected {label} vector length.");
        }
    }

    private static OnnxInferenceOutput[] Execute(CompiledOnnxStage[] plan, NamedOnnxValue[] feeds,
        SessionOptions options, CancellationToken token)
    {
        var original = feeds.ToDictionary(x => x.Name);
        var results = new Dictionary<int, Dictionary<string, byte[]>>();
        foreach (var stage in plan)
        {
            token.ThrowIfCancellationRequested();
            var inputs = stage.InputNames.Select(name => original.TryGetValue(name, out var input) ? input :
                TensorCodec.Decode(name, results[stage.PredecessorIndices.Single(i => results[i].ContainsKey(name))][name])).ToArray();
            new ExecutionAdmission(stage.ModelBytes, stage.EstimatedMemoryBytes, 64 << 20, token).Verify(inputs, token);
            using var session = new InferenceSession(stage.ModelBytes, options);
            using var outputs = session.Run(inputs);
            var copy = outputs.Select(value => InferenceTensors.Copy(value, 64 << 20)).Reverse().ToArray();
            if (stage.IsTerminal) return copy;
            results.Add(stage.Index, copy.ToDictionary(item => item.Name,
                item => TensorCodec.Encode(item.Data!, item.Dimensions!, 64 << 20)));
        }
        throw new InvalidDataException("A terminal stage is required.");
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { return; }
        throw new InvalidDataException("A malformed gradient or stale checkpoint was admitted.");
    }

    private static async Task RejectBadGradientsAsync(SgdFixture data, CapturedSgdProgram program,
        TrainingRoundDto round, double loss, (string Name, long[] Dimensions, float[] Values)[] valid,
        CancellationToken token)
    {
        const string invalid = "Invalid ONNX training artifact";
        await RejectWorkerAsync(valid, invalid, new string('0', 64));
        var gradients = valid.ToArray();
        gradients[0].Name = gradients[1].Name;
        await RejectWorkerAsync(gradients, invalid);
        gradients[0] = (valid[0].Name, [valid[0].Values.Length], valid[0].Values);
        await RejectWorkerAsync(gradients, invalid);
        gradients[0] = (valid[0].Name, valid[0].Dimensions, valid[0].Values.ToArray());
        gradients[0].Values[0] = float.NaN;
        await RejectWorkerAsync(gradients, "Training produced non-finite");
        Console.WriteLine("PASS SGD rejects stale parameter versions, duplicate names, incorrect shapes and NaN gradients.");

        async Task RejectWorkerAsync((string Name, long[] Dimensions, float[] Values)[] candidate,
            string expected, string? digest = null)
        {
            try
            {
                await TrainingWorkerClient.ApplyStepAsync(data.Training, data.Optimizer, data.Initial, data.Initial,
                    round, .02m, digest ?? program.ParameterSha256, loss, candidate, null, token);
            }
            catch (InvalidOperationException failure) when (failure.Message.StartsWith(expected, StringComparison.Ordinal))
            {
                return;
            }
            throw new InvalidDataException("A malformed gradient reached a committed checkpoint.");
        }
    }
}
