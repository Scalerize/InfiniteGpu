using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Training;
using InfiniteGPU.PartitionTests;
using InfiniteGPU.TrainingTests;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    internal const int TrainingRounds = 2;
    private sealed record DeliveredCheckpoint(string Name, string Format, string? FileUrl, string? Sha256, long? Bytes);
    internal static int InputRanks(bool shared) => shared ? 3 : 2;

    internal async Task<int> RunSgdAsync(string fixtures, bool onnxSource, bool shared, bool integratedLoss, AppDbContext db,
        SgdCapacity pressure, CancellationToken ct, bool combined = false, string? frozen = null,
        ArchitectureProfile? measurements = null, bool compile = false)
    {
        int count = 0;
        string root = frozen ?? Path.Combine(fixtures, integratedLoss ? "sgd-shared-scalar" : shared ? "sgd-shared" :
            onnxSource ? "paired-onnx" : "paired-transformers");
        using var prepared = frozen == null ? null : await FrozenFixture.OpenAsync(root, ct, compile);
        var data = prepared?.Data ?? new SgdFixture(root, compile: compile);
        if (compile) Console.WriteLine("Verified C# compilation of training graph, optimizer and starting checkpoint.");
        Check(data.Reference.Length >= 3, "Missing PyTorch trajectory.");
        var splits = combined ? TrialOrder(Split.InputPlan, data.Name switch
        {
            "frozen-peft" or "paired-transformers" or "sgd-shared-scalar" or "frozen-module-mse" => 1,
            "frozen-half" or "paired-onnx" or "frozen-diffusers" => 2,
            _ => 0
        }) : ExplicitSplits;
        foreach (var split in splits)
        {
            if (split == Split.Layers) pressure.LowerFirstStageCapacity();
            count += await RunProgramAsync(root, data, split, InputRanks(shared), db, pressure, ct, measurements);
        }
        return count;
    }

    private async Task<int> RunProgramAsync(string root, SgdFixture data, Split split, int ranks,
        AppDbContext db, SgdCapacity pressure, CancellationToken ct, ArchitectureProfile? measurements)
    {
        const decimal rate = .02m;
        const int epochs = TrainingRounds;
        int batches = split is Split.InputPlan or Split.InputLayers or Split.InputTensor ? 3 : 1;
        int width = split switch { Split.InputPlan => 1, Split.InputTensor or Split.Tensor => 2, _ => 3 };
        bool mixed = _mixedOwner != null;
        string path = mixed ? "/api/mixed/tasks" : TaskPath;
        Guid taskId = Guid.NewGuid(), initialSubtaskId = Guid.NewGuid();
        var quote = await ApiAsync<Quote>(path + "/training/quote",
            new { taskId, source = "onnx", maxTrainingSteps = epochs }, ct);
        Check(quote.QuoteId != null && (Usd(quote.MaximumUsd) == 0) == Personal, "Invalid training quote.");

        Task<string> Upload(string name, string extension, byte[] bytes) =>
            UploadAsync(taskId, initialSubtaskId, TaskUploadFileType.Model, name, extension, bytes, ct, path);
        var modelUrl = await Upload("model", "onnx", data.Training);
        var capture = data.Descriptor;
        if (split != Split.Inputs)
            capture = capture with
            {
                TensorParallel = split is Split.Tensor or Split.InputTensor,
                ProgramUrl = await Upload("program", "onnx", data.Graph),
                ManifestUrl = await Upload("manifest", "json", data.ManifestBytes),
                TrainingUrl = modelUrl
            };
        var inputs = new List<object>();
        var outputs = new List<object>();
        foreach (var binding in data.Inputs.Concat(data.Targets))
        {
            string name = binding.Name;
            var bytes = await File.ReadAllBytesAsync(Path.Combine(root, name + ".npy"), ct);
            bool target = data.Targets.Contains(binding);
            var fileUrl = await UploadAsync(taskId, initialSubtaskId, TaskUploadFileType.Input,
                target ? "target_" + name : name, "npy", bytes, ct, path);
            var list = target ? outputs : inputs;
            list.Add(new { tensorName = name, payloadType = InferencePayloadType.Binary, fileUrl });
        }
        var body = new
        {
            taskId, initialSubtaskId, name = data.Name, type = TaskType.Train, fillBindingsViaApi = false,
            modelUrl,
            optimizerModelUrl = await Upload("optimizer", "onnx", data.Optimizer),
            checkpointUrl = await Upload("checkpoint", "ckpt", data.Initial),
            training = new
            {
                inputs, outputs, sampleCount = 4, learningRate = rate, epochs, batchSize = 0,
                gradientAccumulationSteps = 1, capturedSgd = split == Split.Inputs ? null : capture,
                distributed = split == Split.Inputs ? new DistributedTrainingOptionsDto
                {
                    Enabled = true, WorkerCount = ranks, LocalEpochs = 1,
                    AggregationStrategy = TrainingShardPlanner.SynchronousSgd
                } : null,
                maxTrainingSteps = epochs, quote.QuoteId, maxCostUsd = Usd(quote.MaximumUsd)
            },
            partitioning = split == Split.Inputs ? null :
                new PartitioningOptionsDto { Enabled = true, RequestedStageCount = width, MicroBatchCount = batches }
        };
        bool repeatCommit = split is Split.InputLayers or Split.InputTensor;
        var replay = batches > 1 ? pressure.RepeatFirstStageReceipt(repeatCommit) : null;
        if (measurements != null) await measurements.BeginAsync(ct);
        long started = Stopwatch.GetTimestamp();
        var jobs = await SubmitMatrixAsync(taskId, data.Name, split, db,
            () => ApiAsync<TaskDto>(path + "/create", body, ct), ct);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var leases = await ReadLeases(db, taskId).ToArrayAsync(ct);
        if (measurements != null)
            await measurements.ReportAsync(leases, data.Name, split.ToString(), elapsed, ct);
        if (replay != null)
        {
            var retried = await replay.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Check(jobs.Single(job => job.Id == retried).OutputArtifacts.Single().TensorName ==
                (repeatCommit ? "updated_weights" : SgdMicroBatchDto.Output), "Repeated the wrong stage.");
            await VerifyRepeatedStageAsync(taskId, jobs, retried, ct, epochs, repeatCommit);
        }
        var execution = await VerifyMatrixAsync(db, taskId, jobs, split, capture.ProgramSha256, epochs, true, ct, ranks,
            batches, assignments: leases);
        if (split != Split.Inputs) await VerifySgdTopologyAsync(taskId, jobs, epochs, batches, ct);
        var updates = jobs.SelectMany(j => j.OutputArtifacts).Where(a => a.Training?.ShardIndex == -1)
            .OrderBy(a => a.Training!.RoundIndex).ToArray();
        Check(updates.Length == epochs, "A global checkpoint is missing.");
        var delivered = await ApiAsync<DeliveredCheckpoint[]>($"/api/tasks/{taskId:D}/results", null, ct);
        Check(delivered is [{ Name: "updated_weights", Format: "ckpt" } file] &&
            file.FileUrl == updates[^1].FileUrl && file.Bytes == updates[^1].Training!.CheckpointBytes &&
            string.Equals(file.Sha256, updates[^1].Training!.CheckpointSha256, StringComparison.OrdinalIgnoreCase),
            "The public result does not identify the unique final checkpoint.");
        Console.WriteLine($"Verified delivered checkpoint, bytes={delivered[0].Bytes}.");
        string source = capture.CheckpointSha256;
        string? workload = null;
        byte[] checkpoint = [];
        double error = 0;
        for (int step = 0; step < updates.Length; step++)
        {
            var artifact = updates[step];
            var report = artifact.Training ?? throw new InvalidDataException("A terminal update requires a report.");
            workload ??= report.WorkloadSha256;
            Check(report.RoundIndex == step && report.ShardIndex == -1 && report.SampleCount == 4 &&
                report.OptimizerSteps == 1 && report.BatchCount == 1 && report.WorkloadSha256 == workload &&
                report.GraphSha256.Equals(capture.GraphSha256, StringComparison.OrdinalIgnoreCase) &&
                report.SourceSha256.Equals(source, StringComparison.OrdinalIgnoreCase) &&
                report.Encoding == (step + 1 == epochs ? TrainingCheckpointEncoding.Complete :
                    TrainingCheckpointEncoding.GlobalParameters), "Broken training checkpoint chain.");
            Check(Math.Abs(data.Reference[step].Loss - report.MeanLoss) < 2e-5, "Distributed loss differs from PyTorch.");
            checkpoint = await _artifacts.DownloadModelAsync(artifact.FileUrl!, _token, ct);
            source = Convert.ToHexString(SHA256.HashData(checkpoint));
            Check(source.Equals(report.CheckpointSha256, StringComparison.OrdinalIgnoreCase) &&
                checkpoint.LongLength == report.CheckpointBytes, "Checkpoint hash mismatch.");
            if (step + 1 < epochs)
            {
                if (split != Split.Inputs)
                    Check(report.TrainableSha256 == VectorDigest(checkpoint), "A compact parameter digest changed.");
                VerifyWeights(checkpoint, data.Reference[step].After);
            }
        }

        if (data.UpdateOnly)
        {
            // The frozen graph exposes private weights only during the backward pass.
            // Reopen the final ORT state under a fresh worker and ask the optimizer
            // to validate the exact vector before exporting it with a zero adjoint.
            var restart = TrainingShardPlanner.FirstRound(2, 1, TrainingShardPlanner.SynchronousSgd, 0, Guid.NewGuid()) with
            {
                BaseCheckpoint = new("new-basis", source, checkpoint.LongLength),
                ExpectedSourceSha256 = source, ExpectedSamples = 4, ExpectedWorkloadSha256 = workload
            };
            var zero = data.Parameters.Select(p =>
                (p.Name, p.Shape.Select(x => (long)x).ToArray(), new float[p.Values.Length])).ToArray();
            var exact = updates[^1].Training!.TrainableSha256 ?? throw new InvalidDataException("Missing vector digest.");
            var recovered = await TrainingWorkerClient.ApplyStepAsync(data.Training, data.Optimizer, checkpoint, checkpoint,
                restart, rate, exact, 0, zero, null, ct);
            TrainingBarrier.ValidateStep(restart, recovered.Report);
            Check(recovered.Report.TrainableSha256 == exact && VectorDigest(recovered.Checkpoint) == exact,
                "The final ORT checkpoint changed during restart.");
            VerifyWeights(recovered.Checkpoint, data.Reference[epochs - 1].After);
            Console.WriteLine($"PASS training {data.Name} split={split}, {epochs} updates, {execution.Runs} runs, " +
                $"{execution.Remote} cross-PC links, max parameter error {error:E3}, exact frozen checkpoint restart.");
            return execution.Runs;
        }

        // Open the delivered native checkpoint in a fresh AppContainer. A third ordinary
        // full-batch update must reproduce the independent PyTorch trajectory.
        var resumed = await TrainingWorkerClient.TrainAsync(data.Training, data.Optimizer, checkpoint, [],
            data.Inputs, data.Targets, 1, 0, 1, 0, 1, rate,
            TrainingShardPlanner.FirstRound(1, 1, TrainingShardPlanner.SynchronousSgd, 0), null, ct);
        Check(Math.Abs(resumed.Report.MeanLoss - data.Reference[epochs].Loss) < 2e-5, "Restart loss differs from PyTorch.");
        VerifyWeights(resumed.Checkpoint, data.Reference[epochs].After);
        Console.WriteLine($"PASS training {data.Name} split={split}, {epochs} updates, {execution.Runs} runs, " +
            $"{execution.Remote} cross-PC links, max parameter error {error:E3}, restart loss {resumed.Report.MeanLoss:G8}.");
        return execution.Runs;

        static string VectorDigest(byte[] bytes) =>
            Convert.ToHexString(SHA256.HashData(bytes.AsSpan(TrainingCheckpointEncoding.HeaderBytes)));

        void VerifyWeights(byte[] bytes, float[] expected)
        {
            var values = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(TrainingCheckpointEncoding.HeaderBytes));
            Check(values.Length == expected.Length, "Wrong trainable parameter count.");
            for (int i = 0; i < values.Length; i++)
                error = Math.Max(error, Math.Abs(values[i] - expected[i]));
            Check(error <= 2e-5, "A distributed weight differs from PyTorch.");
        }
    }
}
