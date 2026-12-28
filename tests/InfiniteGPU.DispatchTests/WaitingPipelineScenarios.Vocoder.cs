using System.Text.Json;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task CheckWaitingVocoderAsync(AppDbContext db, WorkerConnection pc)
    {
        const string task = "text-to-audio";
        var config = new VocoderConfiguration { PriorEncoderNumFlows = 2 };
        var model = new PipelineNetwork(PipelineFamily.Vits, 2, 192, 768, 2, 1024, config.PriorEncoderNumFlows,
            config.Hop, 22050, Vocoder: config.Geometry());
        // Metadata only. A 5 GiB expanded filter cannot be resident on this 4 GiB PC.
        var kernel = new WeightSlice("text_encoder.encoder.layers.0.feed_forward.conv_1.weight",
            "voice", 0, 5 * GiB / 2, "BF16", [4096, 65536, 5]);
        var slices = Enumerable.Range(0, model.Blocks).Select(i =>
            new WeightSlice($"other.{i}.bias", "voice", 0, 2, "BF16", [1])).Append(kernel).ToArray();
        var bundle = new PipelineBundle("local/voice", new string('b', 40), task, "vits", "", [])
            { Network = model, Layout = model.Measure(slices, 1024), Program = new("vits", [task]) };
        var reader = new PipelineCapacityReader(db, database.Clock, database.Options);
        var queue = new WaitingInference(db, database.Clock, new DeferredCatalog(bundle), reader,
            database.Options, Options.Create(new InferenceOptions()));
        var service = database.Service(db);
        var unqualified = await ConnectAsync(db, "unqualified-voice", Other, Hardware(available: 4 * GiB));
        foreach (var (join, requested, maximum) in new[] { (false, 0, 64), (true, 0, 5), (true, 2, 8) })
        {
            var definition = new TemplateDefinition("huggingface", bundle.Repository,
                [new("text", "text")], [new("audio", "audio", "wav")], bundle.Revision, task,
                WorkerCount: 2, Partitioning: requested > 0 ? new() { Enabled = true, RequestedStageCount = requested } : null);
            var signature = new ModelSignature(definition.Source, bundle.Repository, definition.Inputs, definition.Outputs,
                bundle.Revision, task, kernel.Length);
            var policy = new PipelineLimits
            {
                RuntimeMiB = 128, AllocationMarginPercent = 0, MatrixWorkspaceMiB = 0, SpeechWindowCharacters = 20,
                MaxAudioOutputSeconds = 9, MaxStageRuns = maximum
            };
            string[] texts = join ? ["Un extrait.", "Phrase numéro un. Deuxième partie. Troisième partie."] : ["Bonjour !"];
            var input = new BoundInputs(texts.Select(t => new Dictionary<string, JsonElement>
                { ["text"] = JsonSerializer.SerializeToElement(t) }).ToArray(), 0);
            var preview = PipelineSchedule.Create(definition, input, bundle, policy, []);
            Require(preview.Deferred?.AssemblyItems == (join ? texts.Length : 0));
            Require(preview.Inputs.Length == (join ? 3 : 1));
            if (join) Require(preview.Stages.Length == Math.Max(1, requested) && preview.Assembly != null);
            if (requested == 2)
            {
                var tight = Present(preview.Deferred) with { Policy = policy with { MaxStageRuns = 7 } };
                var job = new PipelineJob(bundle.Repository, bundle.Revision, task, kernel.Length,
                    definition.Inputs, definition.Outputs, 1, PipelineBundle.Runtime, tight.Policy);
                try
                {
                    _ = PipelineSchedule.Refit(new(tight, job, null), bundle,
                        [new(pc.Id, 3 * GiB, 16 * GiB, 1, 100, 1, false) { SupportsTensorSections = true }], 3);
                    throw new InvalidDataException("A deferred voice plan omitted the final assemblies.");
                }
                catch (AdmissionException error) when (error.Status == 422 && error.Message.Contains("MaxStageRuns")) { }
            }
            var id = Guid.NewGuid();
            var price = new RateCard().Compute(texts.Length, preview.PeakBytes * texts.Length, 0, false, false);
            var writer = new ModelRunWriter(db, database.Clock, new RunContext(), null!, null!, Options.Create(policy));
            await writer.PipelineAsync(Requester, id, "offline voice", definition, input, signature, preview, price, _ct);
            db.ChangeTracker.Clear();
            var before = await PipelineRows(db, id).ToArrayAsync(_ct);
            Require(before.All(row => row.Stage == null && row.Group == null));
            Require((await service.ReserveBatchAsync([pc.Id, unqualified.Id], _ct)).Count == 0);
            LiveWorkers.Remove(pc);
            LiveWorkers.Register(unqualified);
            try
            {
                Require(await queue.RefitAsync(Guid.Empty, _ct) == (before[0].Id, false));
                var untouched = await PipelineRows(db, id).ToArrayAsync(_ct);
                Require(before.SequenceEqual(untouched));
            }
            finally
            {
                LiveWorkers.Remove(unqualified);
                LiveWorkers.Register(pc);
            }
            database.Sql.Reset();
            Require(await queue.RefitAsync(Guid.Empty, _ct) == (before[0].Id, true));
            Require(database.Sql.Statements.Count(q => q.Contains("JSON_MODIFY")) == 1);
            var after = await PipelineRows(db, id).ToArrayAsync(_ct);
            Require(after.Length == before.Length && after.All(r => r.Price == before[0].Price &&
                r.Id == before[r.Position].Id && r.Spec.StartsWith(PipelineSpec.TensorPrefix, StringComparison.Ordinal)));
            foreach (var row in after)
            {
                var data = Present(JsonSerializer.Deserialize<PipelineParameters>(row.Parameters, JsonSerializerOptions.Web));
                Require(data.Pipeline.ExtendedStreaming && data.Passage == preview.Inputs[row.Position].Passage &&
                    data.Inputs["text"].GetRawText() == preview.Inputs[row.Position].Fields["text"].GetRawText());
                if (join) Require(data.Partition?.Stages.Length == Math.Max(1, requested) &&
                    row.Stage != null && row.Group != null);
            }
            Require(await service.AcceptSubtaskAsync(after[0].Id, unqualified.ProviderId, unqualified.Id, _ct) == null);
            int runs = 0;
            var audio = new Dictionary<int, string>();
            var assembled = new HashSet<int>();
            while (true)
            {
                var grant = (await service.ReserveBatchAsync([pc.Id], _ct)).Single();
                var work = grant.Subtask;
                Require(work.TaskId == id && ++runs <= policy.MaxStageRuns);
                var data = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Params, JsonSerializerOptions.Web));
                bool transfer = data.Partition is { } part && part.Index + 1 < part.Stages.Length;
                string output = transfer ? "activation" : "audio", format = transfer ? "igpa" : "wav";
                string url = ArtifactReference.Create(id, work.Id, TaskUploadFileType.Output, output, format);
                if (data.Assembly is { } pieces)
                {
                    Require(assembled.Add(work.ShardIndex));
                    var passage = Present(preview.Inputs.First(row => row.Position == work.ShardIndex).Passage);
                    Require(pieces.Select(p => p.FileUrl).SequenceEqual(
                        Enumerable.Range(passage.First, passage.Count).Select(i => audio[i])));
                }
                else if (data.Passage != null && !transfer) audio.Add(work.ShardIndex, url);
                Advance(2);
                var report = new SubmitResultDto
                {
                    SubtaskId = work.Id, LeaseId = grant.LeaseId, CompletedAtUtc = DateTimeOffset.UtcNow,
                    Metrics = new ExecutionMetricsDto { Device = "cpu", ComputeSeconds = 1, DurationSeconds = 1, WorkingBytes = 1024 },
                    Outputs = new[] { new { tensorName = output, payloadType = "Binary", format, fileUrl = url,
                        bytes = 1024, sha256 = new string('a', 64) } }
                };
                if (Present(await service.CompleteSubtaskAsync(Lease(grant), report, _ct)).TaskCompleted) break;
            }
            Require(join ? runs == maximum && assembled.SetEquals([0, 1]) : runs == 1);
            Require(await db.TaskItems.CountAsync(i => i.TaskId == id && i.ResultSubtaskId != null, _ct) == texts.Length);
            Require(await db.Tasks.AnyAsync(t => t.Id == id && t.Status == TaskState.Completed &&
                t.PricingJson == before[0].Price && t.ChargedUsd <= price.Maximum, _ct));
            Console.WriteLine($"PASS offline VITS, examples={texts.Length}, passages={after.Length}, runs={runs}, ordered output and unchanged price.");
        }
    }
}
