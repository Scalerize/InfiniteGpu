using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Auth.Application;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.OnnxClusterTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string CheckpointPage = "ProgrammaticAccess.TrainingResult";
    private const string AdapterPage = "Language.Checkpoints";

    private void CheckTrainingPage(bool hasOutput, bool adapter = false)
    {
        var statements = database.Sql.Statements;
        Require(statements.Count(sql => sql.Contains("ProgrammaticAccess.Ticket")) == 1);
        Require(!statements.Any(sql => sql.Contains("ProgrammaticAccess.ResultsPage")));
        var pages = statements.Where(sql => sql.Contains(CheckpointPage) || sql.Contains(AdapterPage)).ToArray();
        Require(pages.Length == (hasOutput ? 1 : 0));
        if (hasOutput)
            Require(pages[0].Contains(adapter ? AdapterPage : CheckpointPage) &&
                pages[0].Contains("[BillingKeyId]") && pages[0].Contains("[UserId]") &&
                pages[0].Contains("[ResultData]") && pages[0].Contains("TOP(") &&
                pages[0].Contains("[ReplacedById] IS NULL") && !pages[0].Contains("[Params]") &&
                pages[0].Contains("[ExecutionSpecJson]") == adapter);
    }

    private static Uri CheckpointUrl(RunResultsDto result)
    {
        Require(result is { Terminal: true, Status: TaskState.Completed, Next: null, Items.Count: 1 });
        var item = result.Items.Single();
        Require(item is { Index: 0, Outputs.Count: 1 });
        var value = item.Outputs["updated_weights"];
        Require(value.GetProperty("format").GetString() == "ckpt");
        var url = new Uri(Present(value.GetProperty("url").GetString()));
        Require(url.IsLoopback);
        return url;
    }

    // The full SGD scenarios already have an actual settled plan with a replaced lease.
    // Sign locally only. The HTTP scenario below separately exercises API key scoping and storage.
    private async Task CheckRunCheckpointAsync(AppDbContext db, Guid id, WorkerLease lease)
    {
        var host = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        using var storage = new TaskArtifactStorage(new BlobServiceClient("UseDevelopmentStorage=true"),
            Options.Create(new AzureStorageOptions()), host.Environment);
        var scope = new RunContext();
        var results = new RunResults(new RunHistory(db, storage, database.Service(db), new AdapterStorage(storage)),
            new TemplateStore(db, scope, Options.Create(new InferenceOptions())), scope);
        database.Sql.Reset();
        var url = CheckpointUrl(await results.ReadAsync(Requester, id, 0, _ct));
        CheckTrainingPage(true);
        var source = ArtifactReference.Create(id, lease.SubtaskId, TaskUploadFileType.CheckpointShard, "aggregate", "ckpt");
        Require(ArtifactReference.TryParse(source, out var address));
        Require(storage.Read(address, Requester, lease.LeaseId).AbsolutePath == url.AbsolutePath);
        database.Sql.Reset();
        Require((await results.ReadAsync(Requester, id, 1, _ct)).Items.Count == 0);
        CheckTrainingPage(false);
    }

    internal async Task PublicTrainingResultsAsync(string? script)
    {
        await SeedAsync();
        await using var db = database.Open(new SqlTrace());
        Require(await db.Users.Where(u => u.Id == Requester)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 1);
        await using var emulator = script == null ? null : await LocalStorage.StartAsync(script, _ct);
        await using var app = await StartHostAsync(new FakeGateway(), true, replace: services =>
        {
            services.RemoveAll<ITaskResourceEstimator>();
            services.AddSingleton<ITaskResourceEstimator, TrainingResourcesFixture>();
            if (emulator == null) return;
            services.RemoveAll<BlobServiceClient>();
            services.AddSingleton(emulator.CreateClient());
        });
        using var http = HostClient(app);
        await using var scope = app.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<TaskArtifactStorage>();
        var json = app.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        var owner = Jwt(app, Requester);
        var direct = await IssueAsync("Results");
        var sibling = await IssueAsync("Same owner");
        var hardware = Hardware(protocol: HardwareCapabilitiesDto.CaptureProtocol);
        var first = await ConnectAsync(db, "api-training-left", Provider, hardware);
        var second = await ConnectAsync(db, "api-training-right", Other, hardware);
        var service = database.Service(db);
        try
        {
            foreach (var (distributed, cancel) in new[] { (false, false), (true, false), (false, true) })
            {
                var job = TrainingInput(5, 1, 4, 1, distributed);
                using var pricing = await HostRequestAsync(http, "/v1/tasks/training/quote", direct.Secret,
                    new TrainingQuoteRequest(job.TaskId, "onnx", 2));
                Require(pricing.StatusCode == HttpStatusCode.OK);
                var quote = Present(await pricing.Content.ReadFromJsonAsync<QuoteDto>(json, _ct));
                var payload = new
                {
                    source = "onnx", job.TaskId, job.InitialSubtaskId, job.ModelUrl, job.OptimizerModelUrl,
                    job.CheckpointUrl, job.Type,
                    training = job.Training with { QuoteId = quote.QuoteId,
                        MaxCostUsd = decimal.Parse(quote.MaximumUsd, CultureInfo.InvariantCulture) }
                };
                using var created = await HostRequestAsync(http, "/v1/tasks/create", direct.Secret, payload);
                Require(created.StatusCode == HttpStatusCode.Created &&
                    created.Headers.Location?.OriginalString == $"/v1/runs/{job.TaskId}");
                var accepted = Present(await created.Content.ReadFromJsonAsync<TaskDto>(json, _ct));
                Require(accepted.Id == job.TaskId && accepted.EstimatedCost > 0 && accepted.ViaApi);
                var pending = await PageAsync(job.TaskId, false);
                Require(!pending.Terminal && pending.Items.Count == 0 && pending.ChargedUsd == null);
                if (cancel)
                {
                    using var cancelled = await HostRequestAsync(http, $"/v1/runs/{job.TaskId}/cancel", direct.Secret, new { });
                    Require(cancelled.StatusCode == HttpStatusCode.OK);
                    await CheckReplayAsync(accepted, payload, 0);
                    continue;
                }

                var bytes = Enumerable.Repeat(distributed ? (byte)42 : (byte)43, distributed ? 100 : 96).ToArray();
                Uri? expected = null;
                async Task<SubmitResultDto> Finish(Assignment grant)
                {
                    var rank = distributed ? -1 : 0;
                    Require(grant.Subtask.ShardIndex == rank && grant.Subtask.TaskId == job.TaskId);
                    expected = await SaveCheckpointAsync(job.TaskId, Lease(grant), rank, bytes);
                    return CheckpointResult(grant, 5, alter: report =>
                        report with { CheckpointSha256 = Convert.ToHexString(SHA256.HashData(bytes)) }, workingBytes: GiB / 2);
                }
                if (distributed) await FinishPartialBatchAsync(db, first, second, job, Finish);
                else
                {
                    var grant = Present(await service.AcceptSubtaskAsync(job.InitialSubtaskId, first.ProviderId, first.Id, _ct));
                    Advance(10);
                    var report = await Finish(grant);
                    Require(Present(await service.CompleteSubtaskAsync(Lease(grant), report, _ct)).TaskCompleted);
                    Require(Present(await service.CompleteSubtaskAsync(Lease(grant), report, _ct)).Replay);
                }
                var before = await SettlementForRun(db, Requester, job.TaskId, _ct);
                await CheckReplayAsync(accepted, payload, distributed ? 5 : 1);
                await CheckAsync(job.TaskId, bytes, Present(expected));
                Require(await SettlementForRun(db, Requester, job.TaskId, _ct) == before);
            }
            await CheckStagedAsync();
            await CheckAdapterResultsAsync(db, http, first, second, direct, sibling, SaveFileAsync, PageAsync, DownloadAsync);
            Console.WriteLine("PASS GET training results, single worker, 2 rounds and partial reducer, staged SGD, " +
                "LoRA by layers and tensors, unchanged ceiling on settled and cancelled retries, " +
                $"same-owner key isolation, one ticket and one result SELECT, no extra debit, download={emulator != null}.");
        }
        finally { await app.StopAsync(CancellationToken.None); }

        async Task CheckReplayAsync(TaskDto accepted, object payload, int debits)
        {
            var id = accepted.Id;
            var status = debits == 0 ? TaskState.Failed : TaskState.Completed;
            var before = await SettlementForRun(db, Requester, id, _ct);
            Require(before.Status == status && before.Maximum == accepted.EstimatedCost &&
                before.Debits == debits && before.Credits == debits && before.Debited < before.Maximum &&
                (debits == 0 ? before.Debited == 0 : before.Charge == before.Debited && before.Charge > 0));

            database.Sql.Reset();
            using var retry = await HostRequestAsync(http, "/v1/tasks/create", direct.Secret, payload);
            Require(retry.StatusCode == HttpStatusCode.Created && retry.Headers.Location?.OriginalString == $"/v1/runs/{id}");
            var replay = Present(await retry.Content.ReadFromJsonAsync<TaskDto>(json, _ct));
            Require(replay.Id == id && replay.Status == status && replay.EstimatedCost == accepted.EstimatedCost &&
                replay.ViaApi && !database.Sql.Statements.Any(s => s.Contains("Pricing.Budget")));

            using var detail = await HostRequestAsync(http, $"/api/tasks/{id}", owner);
            Require(detail.StatusCode == HttpStatusCode.OK);
            var history = Present(await detail.Content.ReadFromJsonAsync<TaskDto>(json, _ct));
            Require(history.Status == status && history.EstimatedCost == before.Debited && history.ViaApi);
            using var bill = await HostRequestAsync(http, $"/v1/runs/{id}/receipt", direct.Secret);
            Require(bill.StatusCode == HttpStatusCode.OK);
            var receipt = Present(await bill.Content.ReadFromJsonAsync<TaskReceiptDto>(json, _ct));
            var page = await PageAsync(id, debits > 0);
            Require(page.Terminal && page.Status == status && receipt.Status == status && receipt.ReservedUsd == "0" &&
                receipt.MaximumUsd == page.MaximumUsd && receipt.ChargedUsd == page.ChargedUsd &&
                decimal.Parse(receipt.MaximumUsd, CultureInfo.InvariantCulture) == before.Maximum &&
                decimal.Parse(receipt.ChargedUsd, CultureInfo.InvariantCulture) == before.Debited);
            Require(await SettlementForRun(db, Requester, id, _ct) == before);
        }

        async Task<IssuedKeyDto> IssueAsync(string name)
        {
            using var issued = await HostRequestAsync(http, "/api/keys", owner, new CreateKey(name, TemplatesOnly: false));
            Require(issued.StatusCode == HttpStatusCode.Created);
            return Present(await issued.Content.ReadFromJsonAsync<IssuedKeyDto>(json, _ct));
        }

        async Task<RunResultsDto> PageAsync(Guid task, bool hasOutput, int offset = 0, bool adapter = false)
        {
            database.Sql.Reset();
            using var response = await HostRequestAsync(http, $"/v1/runs/{task}?offset={offset}", direct.Secret);
            Require(response.StatusCode == HttpStatusCode.OK, $"Run results returned {(int)response.StatusCode}.");
            CheckTrainingPage(hasOutput, adapter);
            return Present(await response.Content.ReadFromJsonAsync<RunResultsDto>(json, _ct));
        }

        async Task<Uri> SaveCheckpointAsync(Guid id, WorkerLease lease, int rank, byte[] bytes)
        {
            var name = rank < 0 ? "aggregate" : "worker-0";
            var reference = ArtifactReference.Create(id, lease.SubtaskId, TaskUploadFileType.CheckpointShard, name, "ckpt");
            Require(ArtifactReference.TryParse(reference, out var address));
            return await SaveFileAsync(address, lease.LeaseId, bytes);
        }

        async Task<Uri> SaveFileAsync(ArtifactAddress address, Guid leaseId, byte[] bytes)
        {
            if (emulator != null)
            {
                var ticket = await storage.UploadAsync(address, Requester, leaseId, _ct);
                Require(ticket.Uri.IsLoopback && ticket.Uri.Port == emulator.Port);
                using var put = new HttpRequestMessage(HttpMethod.Put, ticket.Uri) { Content = new ByteArrayContent(bytes) };
                put.Headers.Add("x-ms-blob-type", "BlockBlob");
                using var response = await http.SendAsync(put, _ct);
                Require(response.StatusCode == HttpStatusCode.Created);
            }
            return storage.Read(address, Requester, leaseId);
        }

        async Task DownloadAsync(Uri uri, byte[] bytes)
        {
            Require(uri.IsLoopback);
            if (emulator == null) return;
            Require(uri.Port == emulator.Port);
            using var response = await http.GetAsync(uri, _ct);
            Require(response.StatusCode == HttpStatusCode.OK);
            Require((await response.Content.ReadAsByteArrayAsync(_ct)).SequenceEqual(bytes));
        }

        async Task CheckAsync(Guid id, byte[] bytes, Uri expected)
        {
            database.Sql.Reset();
            using var foreign = await HostRequestAsync(http, $"/v1/runs/{id}", sibling.Secret);
            Require(foreign.StatusCode == HttpStatusCode.NotFound);
            CheckTrainingPage(false);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var uri = CheckpointUrl(await PageAsync(id, true));
                Require(uri.AbsolutePath == expected.AbsolutePath);
                await DownloadAsync(uri, bytes);
            }
            Require(await PageAsync(id, false, 1) is { Items.Count: 0, Next: null });
            var taskResults = new TaskResultQuery(new TaskResultStore(db));
            var files = await taskResults.ReadAsync(Requester, id, _ct);
            Require(files is [{ Name: "updated_weights", Format: "ckpt" } result] && result.Bytes == bytes.Length &&
                result.Sha256 == Convert.ToHexString(SHA256.HashData(bytes)));
        }

        async Task CheckStagedAsync()
        {
            // The six stored outcomes include contributions and an older compact
            // update. Only the current optimizer is a public file.
            var task = ResultJobs(6, TaskType.Train);
            task.BillingKeyId = direct.Id;
            var rows = task.Subtasks.ToArray();
            for (int round = 0; round < 2; round++)
            {
                var stage = ResultPlan(task, 1, 3).Single();
                stage.ExecutionPlan.CompletedAtUtc = Now.AddMinutes(round - 1);
                for (int i = 0; i < 3; i++)
                {
                    var row = rows[3 * round + i];
                    row.ShardIndex = i;
                    row.ShardCount = 3;
                    row.ExecutionStage = stage;
                    row.BatchGroupId = stage.ExecutionPlan.Id;
                    ReportResults(row, FileOutput(row, "private_gradient", "igt"));
                }
            }
            var terminal = rows[^1];
            terminal.DeviceId = first.Id;
            terminal.AssignedProviderId = first.ProviderId;
            var lease = new WorkerLease(terminal.Id, Guid.NewGuid(), first.Id, first.ProviderId);
            foreach (var (leaseId, age) in new[] { (Guid.NewGuid(), 25), (lease.LeaseId, 10) })
                terminal.ExecutionLeases.Add(new Entity.ExecutionLease
                {
                    Id = leaseId, DeviceId = lease.DeviceId, ProviderUserId = lease.ProviderId,
                    AcquiredAtUtc = Now.AddSeconds(-age), ReleasedAtUtc = Now.AddSeconds(1 - age), ExpiresAtUtc = Now
                });
            byte[] data = [1, 3, 5, 7];
            var digest = Convert.ToHexString(SHA256.HashData(data));
            var final = new TrainingCheckpointReportDto
            {
                Encoding = TrainingCheckpointEncoding.Complete, RoundIndex = 1, ShardIndex = -1,
                SampleCount = 5, TotalSampleCount = 5, BatchCount = 1, OptimizerSteps = 1, MeanLoss = 0.1,
                CheckpointBytes = data.Length, CheckpointSha256 = digest,
                GraphSha256 = digest, WorkloadSha256 = digest, SourceSha256 = digest
            };
            string Reference(Subtask row, string name = "aggregate") =>
                ArtifactReference.Create(task.Id, row.Id, TaskUploadFileType.CheckpointShard, name, "ckpt");
            void Store(Subtask row, TrainingCheckpointReportDto training, string? url = null) =>
                ReportResults(row, new { tensorName = "updated_weights", payloadType = "Binary", format = "ckpt",
                    bytes = data.Length, sha256 = digest, training, fileUrl = url ?? Reference(row) });
            var prior = final with { Encoding = TrainingCheckpointEncoding.GlobalParameters, RoundIndex = 0 };
            Store(rows[2], prior);
            Store(terminal, final);
            db.Tasks.Add(task);
            await SaveAsync(db);
            await CheckAsync(task.Id, data, await SaveCheckpointAsync(task.Id, lease, -1, data));
            foreach (var (metadata, url) in new[]
            {
                (prior, Reference(terminal)),
                (final, Reference(terminal, "worker-0")),
                (final, Reference(rows[2])),
                (final with { ShardIndex = 0 }, Reference(terminal)),
                (final with { CheckpointSha256 = ResultDigest(0) }, Reference(terminal)),
                (final with { CheckpointBytes = data.Length + 1 }, Reference(terminal))
            })
            {
                Store(terminal, metadata, url);
                Require(await db.Subtasks.Where(s => s.Id == terminal.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.ResultsJson, terminal.ResultsJson), _ct) == 1);
                database.Sql.Reset();
                using var rejected = await HostRequestAsync(http, $"/v1/runs/{task.Id}", direct.Secret);
                Require(rejected.StatusCode == HttpStatusCode.UnprocessableEntity);
                CheckTrainingPage(true);
                await ThrowsAsync<InvalidDataException>(() => new TaskResultStore(db).ReadAsync(Requester, task.Id, _ct));
            }
        }
    }
}
