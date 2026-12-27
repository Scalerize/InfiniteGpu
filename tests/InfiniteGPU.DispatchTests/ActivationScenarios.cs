using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using TypedSignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static HardwareCapabilitiesDto ActivationHardware(bool direct = true) => Hardware(language: true) with
    {
        SupportsPipelines = true, PipelineRuntime = PipelineBundle.Runtime, DirectActivations = direct
    };

    private async Task<Subtask> ActivationPlanAsync(AppDbContext db, int stages = 2, int windows = 1,
        bool personal = false, PipelineGuidance? guidance = null, bool mixed = false,
        PipelineParameters? model = null)
    {
        var task = Jobs();
        var job = task.Subtasks.Single();
        var spec = new PipelineJob("test/activation", new string('a', 40), "text-classification", 1024,
            [new("text", "text")], [new("label", "text")], 4, PipelineBundle.Runtime);
        if (model != null) spec = model.Pipeline;
        else if (guidance != null)
            spec = spec with
            {
                Runtime = PipelineBundle.ComponentRuntime,
                Pipeline = "text-to-video",
                Limits = new() { DiffusionSteps = guidance.Steps, DiffusionSeed = 41 }
            };
        var plan = new Entity.ExecutionPlan
        {
            TaskId = task.Id, Status = ExecutionPlanStatus.Running, CreatedAtUtc = Now
        };
        var parts = model?.Partition?.Stages ?? new PipelineStage[stages];
        Require(parts.Length == stages && (model == null || model.Partition!.ValidateStages() > stages));
        for (int i = 0; i < stages; i++)
        {
            plan.Stages.Add(new Entity.ExecutionStage
            {
                ExecutionPlanId = plan.Id, Index = i, TopologyLevel = i, ModelBlobUri = Model,
                ModelSizeBytes = model == null ? 512 : parts[i].DownloadBytes,
                EstimatedPeakMemoryBytes = model == null ? GiB : parts[i].MemoryBytes, IsTerminal = i == stages - 1
            });
            if (model == null)
            {
                parts[i] = new(i, 1, GiB, 512);
                if (i == guidance?.Block) parts[i] = parts[i] with { Guidance = guidance };
            }
        }
        task.ExecutionPlans.Add(plan);
        task.Items.Add(new Entity.TaskItem { TaskId = task.Id, Position = 0 });
        job.ExecutionSpecJson = JsonSerializer.Serialize(new PipelineSpec("pipeline", spec), JsonSerializerOptions.Web);
        job.Pipeline = true;
        job.ExecutionStageId = plan.Stages.First().Id;
        job.BatchGroupId = plan.Id;
        job.Params = JsonSerializer.Serialize(model ?? new PipelineParameters(spec,
            new() { ["text"] = JsonSerializer.SerializeToElement("test") },
            new(parts, MaxWindows: windows)), JsonSerializerOptions.Web);
        await RunAdmission.SaveAsync(db, task, new RateCard().Compute(1, GiB, 0, false, false),
            new RunContext { Target = mixed ? RunTarget.Mixed : personal ? RunTarget.Personal : RunTarget.Network }, _ct);
        db.ChangeTracker.Clear();
        return job;
    }

    private static SubmitResultDto ActivationReport(Guid taskId, Guid jobId, Guid lease, ActivationFile[] files) =>
        new()
        {
            SubtaskId = jobId, LeaseId = lease, CompletedAtUtc = DateTimeOffset.UtcNow,
            Metrics = new ExecutionMetricsDto { Device = "cpu", ComputeSeconds = 1, DurationSeconds = 1, WorkingBytes = 1024 },
            Outputs = files.Select((file, i) =>
            {
                var name = PipelinePartition.OutputName(i, files.Length);
                return new
                {
                    tensorName = name, payloadType = "Binary", format = "igpa", file.Bytes, file.Sha256,
                    fileUrl = ArtifactReference.Create(taskId, jobId, TaskUploadFileType.Output, name, "igpa")
                };
            }).ToArray()
        };

    private static SubmitResultDto LastReport(Guid jobId, Guid lease) => new()
    {
        SubtaskId = jobId, LeaseId = lease, CompletedAtUtc = DateTimeOffset.UtcNow,
        Metrics = new ExecutionMetricsDto { Device = "cpu", ComputeSeconds = 1, DurationSeconds = 1, WorkingBytes = 1024 },
        Outputs = new[] { new { tensorName = "label", payloadType = "Text", payload = "verified" } }
    };

    internal async Task ActivationsAsync()
    {
        await SeedAsync();
        await RealHandoffAsync(personal: true);
        await RealHandoffAsync(personal: false);
        await ActivationRulesAsync();
        await ActivationWindowsAsync();
        await PersonalActivationAsync();
        await ActivationJoinAsync();
    }

    // No storage or verifier capable of accepting a blob exists on this host. Both ends use
    // the production desktop client, actual SignalR, SQL reservations and native WebRTC.
    private async Task RealHandoffAsync(bool personal)
    {
        await using var db = database.Open();
        await using var app = await LoopbackHost.StartAsync(database.DbOptions, database.Settings, _ct,
            services => services.AddSingleton<TimeProvider>(database.Clock), host =>
            {
                host.UseWebSockets();
                host.MapGet(ClusterProtocol.ActivationLink, ActivationEndpoint.ConnectAsync);
            });
        var left = personal ? Requester : Provider;
        var right = personal ? Requester : Other;
        await using var a = CreateClient(app.BaseAddress, left, $"activation-a-{personal}");
        await using var b = CreateClient(app.BaseAddress, right, $"activation-b-{personal}");
        var grants = Channel.CreateUnbounded<(HubConnection Client, ExecutionRequestedDto Work)>();
        foreach (var client in new[] { a, b })
        {
            client.On<ExecutionRequestedDto>("OnExecutionRequested", work => { grants.Writer.TryWrite((client, work)); });
            await client.StartAsync(_ct);
            await client.InvokeAsync("JoinAvailableTasks", client == a ? left : right, "Provider",
                ActivationHardware() with { PersonalOnly = personal }, _ct);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var job = await ActivationPlanAsync(db, personal: personal);
        await a.InvokeAsync("BroadcastAvailableTasks", ct);
        var (source, producer) = await grants.Reader.ReadAsync(ct);
        Require(job.Id == producer.Subtask.Id && producer.ActivationLinks == null);
        Advance(3);
        var scratch = Directory.CreateTempSubdirectory("InfiniteGPU.Activation.");
        try
        {
            var bytes = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 135);
            var file = new ActivationFile(Path.Combine(scratch.FullName, "result.bin"), bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)));
            await File.WriteAllBytesAsync(file.Path, bytes, ct);
            var senderHub = source.CreateHubProxy<ITaskHub>(ct);
            var sender = Client(senderHub);
            var report = ActivationReport(job.TaskId, job.Id, producer.LeaseId, [file]);
            var started = Stopwatch.GetTimestamp();
            int puts = 0;
            var sent = sender.SendAsync(report, [file], (_, _) =>
            {
                Interlocked.Increment(ref puts);
                return Task.CompletedTask;
            }, ct);
            var next = grants.Reader.ReadAsync(ct).AsTask();
            if (await Task.WhenAny(next, sent) == sent)
                throw new InvalidOperationException($"Direct reservation failed, sent={await sent}, uploads={puts}");
            var (destination, consumer) = await next;
            var link = Present(consumer.ActivationLinks).Single();
            Require(destination != source && link.SourceId == job.Id && link.ReceiverId == consumer.Subtask.Id &&
                link.Receipt == null && !consumer.Subtask.ParametersJson.Contains(link.Ticket));
            var receiverHub = destination.CreateHubProxy<ITaskHub>(ct);
            var receiver = Client(receiverHub);
            var partition = Present(JsonSerializer.Deserialize<PipelineParameters>(consumer.Subtask.ParametersJson,
                JsonSerializerOptions.Web)?.Partition);
            var part = Present(partition.Input);
            var target = Path.Combine(scratch.FullName, "input.activation");
            Require(!await receiverHub.ActivationReady(consumer.Subtask.Id, consumer.LeaseId));
            Require(!await receiverHub.ConfirmActivation(new(consumer.Subtask.Id, consumer.LeaseId, job.Id,
                0, file.Bytes, file.Sha256, Guid.NewGuid())));
            await ThrowsAsync<HubException>(() => receiverHub.SubmitResult(LastReport(consumer.Subtask.Id, consumer.LeaseId)));
            bool ok = await receiver.ReceiveAsync(link, consumer.LeaseId, part, target, ct);
            Require(await sent && ok && puts == 0);
            var saved = await File.ReadAllBytesAsync(target, ct);
            Require(bytes.SequenceEqual(saved));
            await receiver.WaitForCommitAsync(consumer.Subtask.Id, consumer.LeaseId, ct);
            Require((await senderHub.ClaimActivationUploads(job.Id, producer.LeaseId)).Length == 0);
            await source.StopAsync(ct);
            Advance(3);
            var final = LastReport(consumer.Subtask.Id, consumer.LeaseId);
            await receiverHub.SubmitResult(final);
            await receiverHub.SubmitResult(final);
            await using var scope = app.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<DispatchStore>();
            var before = await store.LoadAsync(job.Id, ct);
            var after = await store.LoadAsync(consumer.Subtask.Id, ct);
            Require(before.Siblings == 2 && before.Work.Status == SubtaskStatus.Completed &&
                before.Work.ActivationOfferJson == null && before.Work.ResultsJson?.Contains("fileUrl") == false &&
                SubtaskMapping.CreateDto(before.Attach(), true).OutputArtifacts.Count == 0);
            Require(after.Work.Status == SubtaskStatus.Completed && after.Parent.Status == TaskState.Completed &&
                after.Work.DirectActivationId == job.Id && after.Work.PendingActivationId == null &&
                SubtaskMapping.CreateDto(after.Attach(), true).OutputArtifacts.Single().Payload != null);
            Require(after.Parent.Personal == personal && before.Work.DeviceId != after.Work.DeviceId);
            Require((await TestQueries.State(db, job.Id, ct)).Debits == (personal ? 0 : 1));
            Require(!grants.Reader.TryRead(out _));
            Console.WriteLine($"SQL + SignalR + WebRTC, personal={personal}: {file.Bytes} bytes verified, {puts} PUTs, " +
                $"receiver completed after sender disconnected, {Stopwatch.GetElapsedTime(started).TotalSeconds:F2}s.");
        }
        finally { scratch.Delete(recursive: true); }

        ActivationClient Client(ITaskHub hub) => new(hub, app.BaseAddress, () => true, [], TimeSpan.FromSeconds(12),
            TimeSpan.FromSeconds(1));
    }
}
