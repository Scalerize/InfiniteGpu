using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Training;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.TrainingTests.Integration;

internal sealed class TrainingScenario(Uri host, LoopbackIdentity identity, CancellationToken token)
{
    private sealed record Quote(string QuoteId, string MaximumUsd, string Unit, int Units);
    private static readonly float[] Features = [-3, -2, -1, 0, 1, 2, 3];
    private static readonly float[] Targets = [-5.5f, -3.5f, -1.5f, 0.5f, 2.5f, 4.5f, 6.5f];
    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "linear", name));
    private static byte[] Json(float[] values) =>
        JsonSerializer.SerializeToUtf8Bytes(new { dtype = "float32", shape = new[] { values.Length, 1 }, data = values });

    private readonly Channel<(TrainingClient Client, ExecutionRequestedDto Grant)> _assignments =
        Channel.CreateUnbounded<(TrainingClient, ExecutionRequestedDto)>();

    public async Task RunAsync(string requesterId, string[] users)
    {
        await using var requester = new TrainingClient(host, requesterId, identity.Issue(requesterId));
        await using var first = new TrainingClient(host, users[0], identity.Issue(users[0]));
        await using var second = new TrainingClient(host, users[1], identity.Issue(users[1]));
        await requester.ExpectDeniedAsync("/api/tasks/my-tasks", anonymous: true, token);
        await requester.Hub.StartAsync(token);
        foreach (var provider in new[] { first, second })
        {
            provider.Hub.On<ExecutionRequestedDto>("OnExecutionRequested", grant =>
            {
                if (!_assignments.Writer.TryWrite((provider, grant)))
                    throw new InvalidOperationException("The assignment queue is closed.");
            });
            await provider.JoinAsync(token);
        }
        Console.WriteLine("JWT requester and two one-slot providers connected to the local TaskHub.");
        await RunJobAsync(requester, first, strict: false);
        await RunJobAsync(requester, first, strict: true);
        var starts = first.Starts + second.Starts;
        var reuses = first.Reuses + second.Reuses;
        Check(starts >= 4 && reuses > 0 && starts + reuses == 25, "session isolation and reuse on all assignments");
        Console.WriteLine($"Verified two native session pools with {starts} cold starts and {reuses} reuses.");
    }

    private async Task RunJobAsync(TrainingClient owner, TrainingClient other, bool strict)
    {
        var taskId = Guid.NewGuid();
        var initialSubtaskId = Guid.NewGuid();
        var strategy = strict ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd;
        var epochs = strict ? 2 : 3;
        var batchSize = strict ? 3 : 0;
        int maxTrainingSteps = checked((int)TrainingShardPlanner.ComputeSteps(Features.Length, epochs, batchSize, 1).OptimizerSteps);
        var quote = await owner.ApiAsync<Quote>("/api/tasks/training/quote",
            new { taskId, source = "onnx", maxTrainingSteps }, token);
        var maximum = decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture);
        Check(quote.QuoteId.Length == 48 && quote.Unit == "step" && quote.Units == maxTrainingSteps &&
            maximum > 0, "accepted training ceiling");
        var completed = new TaskCompletionSource<TaskDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new ConcurrentDictionary<Guid, int>();
        using var onProgress = owner.Hub.On<SubtaskProgressUpdateDto>("OnProgressUpdate", update =>
        {
            if (update.Subtask.TaskId == taskId)
                progress.AddOrUpdate(update.Subtask.Id, update.Progress, (_, previous) => Math.Max(previous, update.Progress));
        });
        using var onCompleted = owner.Hub.On<TaskDto>("TaskCompleted", task =>
        {
            if (task.Id == taskId) completed.TrySetResult(task);
        });

        Task<string> Upload(TaskUploadFileType type, string name, string extension, byte[] bytes) =>
            owner.UploadAsync(taskId, initialSubtaskId, type, name, extension, bytes, token);

        var modelUrl = await Upload(TaskUploadFileType.Model, "model", "onnx", Fixture("training_model.onnx"));
        var optimizerModelUrl = await Upload(TaskUploadFileType.Model, "optimizer", "onnx", Fixture("optimizer_model.onnx"));
        var checkpointUrl = await Upload(TaskUploadFileType.Model, "checkpoint", "ckpt", Fixture("checkpoint"));
        var evalModelUrl = await Upload(TaskUploadFileType.Model, "eval", "onnx", Fixture("eval_model.onnx"));
        var features = await Upload(TaskUploadFileType.Input, "features", "json", Json(Features));
        var target = await Upload(TaskUploadFileType.Input, "target_target", "json", Json(Targets));
        var created = await owner.ApiAsync<TaskDto>("/api/tasks/create", new
        {
            taskId, initialSubtaskId, name = "Synthetic training", type = TaskType.Train, fillBindingsViaApi = false,
            modelUrl, optimizerModelUrl, checkpointUrl, evalModelUrl,
            training = new
            {
                epochs, batchSize, gradientAccumulationSteps = 1, learningRate = 0.1m,
                sampleCount = Features.Length, maxTrainingSteps, quote.QuoteId, maxCostUsd = maximum,
                inputs = new[] { new { tensorName = "features", payloadType = InferencePayloadType.Json, fileUrl = features } },
                outputs = new[] { new { tensorName = "target", payloadType = InferencePayloadType.Json, fileUrl = target } },
                distributed = new { enabled = true, workerCount = 2, localEpochs = 1, aggregationStrategy = strategy }
            }
        }, token);
        Check(created.Id == taskId && created.SubtasksCount == 2 && created.EstimatedCost > 0 && created.EstimatedCost <= maximum, "initial assignments");
        Console.WriteLine($"Created {strategy} with four independent model artifacts and two JSON tensors.");
        var sizes = strict ? new[] { 2, 2, 1, 2, 2, 1 } : [2, 2, 2];
        var observed = new HashSet<Guid>();
        TrainingCheckpointReportDto? last = null;
        Guid lastAggregate = default;
        for (var round = 0; round < sizes.Length; ++round)
        {
            var grants = new (TrainingClient Client, ExecutionRequestedDto Grant)[sizes[round]];
            for (var index = 0; index < grants.Length; ++index)
            {
                grants[index] = await TakeAsync(taskId, round, "training", observed);
                Check(grants[index].Grant.Subtask.ExecutionSpec!.Shard!.Count == grants.Length, "active worker count");
            }
            Check(grants.Select(item => item.Client.User).Distinct().Count() == grants.Length, "one slot per provider");
            var workers = await Task.WhenAll(grants.Select((item, index) =>
                item.Client.ExecuteAsync(item.Grant, replay: index == 0 && round == 0, token)));
            var aggregator = await TakeAsync(taskId, round, "training-aggregate", observed);
            lastAggregate = aggregator.Grant.Subtask.Id;
            last = await aggregator.Client.ExecuteAsync(aggregator.Grant, replay: round == 0, token);
            Check(last.SampleCount == workers.Sum(worker => worker.SampleCount), "actual sample count");
            Check(workers.All(worker => worker.Encoding == TrainingCheckpointEncoding.TrainableParameters),
                "training contributions contain only trainable parameters");
            Check(last.Encoding == (round == sizes.Length - 1
                ? TrainingCheckpointEncoding.Complete : TrainingCheckpointEncoding.GlobalParameters),
                "only the final model is a full checkpoint");
            Console.WriteLine($"  Round {round + 1}, providers {grants.Length}, samples {last.SampleCount}, loss {last.MeanLoss:F8}.");
        }
        var final = await completed.Task.WaitAsync(token);
        Check(final.Status == TaskState.Completed && final.SubtasksCount == observed.Count, "terminal task event");
        Check(progress.Count == observed.Count && progress.Values.All(percent => percent >= 90), "requester progress");
        var persisted = await owner.ApiAsync<SubtaskDto[]>($"/api/tasks/{taskId:D}/subtasks", null, token);
        Check(persisted.Length == observed.Count && persisted.All(job => observed.Contains(job.Id) &&
            job.Status == SubtaskStatus.Completed && job.OutputArtifacts.Count == 1 &&
            job.OutputArtifacts[0].Training is not null), "persisted checkpoint reports");
        var receipt = await owner.ApiAsync<TestHost.ComputeLeaseProbe.TrainingReceipt>($"/api/tasks/{taskId:D}/receipt", null, token);
        TestHost.ComputeLeaseProbe.VerifyTraining(created, receipt, maxTrainingSteps, maximum, observed);
        var result = persisted.Single(job => job.Id == lastAggregate).OutputArtifacts.Single();
        Check(result.Training == last && result.FileUrl is not null, "last aggregate artifact");
        var checkpoint = await owner.DownloadAsync(result.FileUrl!, token);
        Check(Convert.ToHexString(SHA256.HashData(checkpoint)) == last!.CheckpointSha256, "downloaded checkpoint");
        await other.ExpectDeniedAsync(result.FileUrl!, anonymous: false, token);
        var loss = await ProbeAsync(checkpoint);
        Check(Math.Abs(loss - (strict ? 0.2209253 : 0.06656)) < 1e-5, "analytic loss on downloaded checkpoint");
        Console.WriteLine($"PASS {strategy}, {observed.Count} unique leases, requester progress, replay, permissions, downloaded loss {loss:F9}.");
    }

    private async Task<(TrainingClient Client, ExecutionRequestedDto Grant)> TakeAsync(
        Guid task, int round, string role, HashSet<Guid> observed)
    {
        var item = await _assignments.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(35), token);
        TestHost.ComputeLeaseProbe.Verify(item.Grant);
        var job = item.Grant.Subtask;
        Check(job.TaskId == task && observed.Add(job.Id) &&
            job.ExecutionSpec?.TrainingRound?.Index == round && job.ExecutionSpec.RunMode == role,
            "unique assignment and checkpoint barrier order");
        return item;
    }

    private async Task<double> ProbeAsync(byte[] checkpoint)
    {
        static NamedOnnxValue Tensor(string name, float[] values) =>
            NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(values, [values.Length, 1]));
        var result = await TrainingWorkerClient.TrainAsync(Fixture("training_model.onnx"), Fixture("optimizer_model.onnx"),
            checkpoint, Fixture("eval_model.onnx"), [Tensor("features", Features)], [Tensor("target", Targets)],
            1, 0, 1, 0, 1, .1m, null, null, token);
        return result.Report.MeanLoss;
    }

    private static void Check(bool success, string condition)
    {
        if (!success) throw new InvalidOperationException($"Failed to verify {condition}.");
    }
}
