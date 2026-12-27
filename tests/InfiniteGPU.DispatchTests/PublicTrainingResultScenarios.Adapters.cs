using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Auth.Application;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckAdapterResultsAsync(AppDbContext db, HttpClient http, WorkerConnection first,
        WorkerConnection second, IssuedKeyDto direct, IssuedKeyDto sibling,
        Func<ArtifactAddress, Guid, byte[], Task<Uri>> save,
        Func<Guid, bool, int, bool, Task<RunResultsDto>> page, Func<Uri, byte[], Task> download)
    {
        var model = new HubRevision("private/decoder", new string('b', 40), false, new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 4, HiddenSize = 512, IntermediateSize = 1024,
            NumAttentionHeads = 8, NumKeyValueHeads = 4, MaxPositionEmbeddings = 512, VocabSize = 8192
        });
        var work = new Workload(128, 16, AdapterRank: 4) { TrainingOnly = true };
        foreach (bool tensor in new[] { false, true })
        {
            var task = ResultJobs(0, TaskType.Train);
            task.BillingKeyId = direct.Id;
            LayerRange[] ranges = tensor ?
            [
                new(0, 4) { Slice = new(0, 2, 0, 4, 0, 2, 0, 512) },
                new(0, 4) { Slice = new(1, 2, 4, 4, 2, 2, 512, 512) }
            ] : [new(0, 1), new(1, 3)];
            var job = new ClusterJob(task.Id, model, work, ranges, 0, 1, .001, 10, 4 << 20);
            job.ValidatePurpose();
            var expected = new Dictionary<string, (Uri Url, byte[] Bytes)>();
            var ranks = new Subtask[2];
            // Insert in reverse order. A superseded result and a newer lease on the
            // wrong PC must not affect the granted file or the order of the parts.
            for (int i = 1; i >= 0; --i)
            {
                var stage = new LanguageStageDto(model.Repository, model.Commit, i, 2, ranges[i].Start,
                    ranges[i].Count, 4, GiB, GiB, work.AdapterRank);
                var rank = ranks[i] = LanguageStages.Create(job, stage, null, Now);
                rank.Status = SubtaskStatus.Completed;
                rank.CompletedAt = Now;
                var pc = i == 0 ? first : second;
                rank.DeviceId = pc.Id;
                rank.AssignedProviderId = pc.ProviderId;
                var accepted = Guid.NewGuid();
                AddLease(pc.Id, accepted, 7);
                AddLease(pc.Id, Guid.NewGuid(), 12);
                AddLease(i == 0 ? second.Id : first.Id, Guid.NewGuid(), 2);
                task.Subtasks.Add(rank);
                if (i == 1)
                {
                    var previous = LanguageStages.Create(job, stage, null, Now.AddMinutes(-1));
                    previous.ReplacedById = rank.Id;
                    previous.Status = SubtaskStatus.Completed;
                    previous.ResultsJson = "{}";
                    task.Subtasks.Add(previous);
                }
                var report = new { tensorName = "stage", payloadType = "Json",
                    payload = JsonSerializer.Serialize(new { index = i, version = 3 }) };
                if (tensor && i != 0) ReportResults(rank, report);
                else
                {
                    byte[] data = [1, (byte)(i + 1), 2, 4];
                    var address = new ArtifactAddress(task.Id, rank.Id, TaskUploadFileType.Output, "adapter", "safetensors");
                    expected.Add(i == 0 ? "adapter" : "adapter_1", (await save(address, accepted, data), data));
                    ReportResults(rank, report, new { tensorName = "adapter", payloadType = "Binary",
                        format = "safetensors", bytes = data.Length, sha256 = Convert.ToHexString(SHA256.HashData(data)),
                        version = 3, fileUrl = address.ToString() });
                }
                void AddLease(Guid device, Guid id, int age) => rank.ExecutionLeases.Add(new Entity.ExecutionLease
                {
                    Id = id, DeviceId = device, ProviderUserId = pc.ProviderId, AcquiredAtUtc = Now.AddSeconds(-age),
                    ReleasedAtUtc = Now.AddSeconds(1 - age), ExpiresAtUtc = Now
                });
            }
            db.Tasks.Add(task);
            await SaveAsync(db);

            database.Sql.Reset();
            using var foreign = await HostRequestAsync(http, $"/v1/runs/{task.Id}", sibling.Secret);
            Require(foreign.StatusCode == HttpStatusCode.NotFound);
            CheckTrainingPage(false);
            database.Sql.CaptureSelectTag = AdapterPage;
            var result = await page(task.Id, true, 0, true);
            await database.Sql.InspectPlanAsync(tensor ? "tensor adapter" : "layer adapters", db, _ct);
            Require(result is { Terminal: true, Next: null, Items.Count: 1, Usage: null });
            var item = result.Items.Single();
            Require(item.Index == 0 && item.Outputs.Keys.SequenceEqual(tensor ? ["adapter"] : new[] { "adapter", "adapter_1" }));
            foreach (var (name, value) in item.Outputs)
            {
                Require(value.GetProperty("format").GetString() == "safetensors");
                var uri = new Uri(Present(value.GetProperty("url").GetString()));
                Require(uri.AbsolutePath == expected[name].Url.AbsolutePath);
                await download(uri, expected[name].Bytes);
            }
            Require(await page(task.Id, false, 1, true) is { Items.Count: 0, Next: null });

            // Tensor followers cannot publish another checkpoint. In a layer
            // split the same omission must instead fail the entire result.
            var follower = ranks[1];
            if (tensor) ReportResults(follower, new { tensorName = "adapter" });
            else ReportResults(follower, new { tensorName = "stage" });
            Require(await db.Subtasks.Where(s => s.Id == follower.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.ResultsJson, follower.ResultsJson), _ct) == 1);
            await RejectedAsync();
            Require(await db.Subtasks.Where(s => s.Id == follower.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, SubtaskStatus.Failed), _ct) == 1);
            await RejectedAsync();

            async Task RejectedAsync()
            {
                database.Sql.Reset();
                using var response = await HostRequestAsync(http, $"/v1/runs/{task.Id}", direct.Secret);
                Require(response.StatusCode == HttpStatusCode.UnprocessableEntity);
                CheckTrainingPage(true, true);
            }
        }
    }
}
