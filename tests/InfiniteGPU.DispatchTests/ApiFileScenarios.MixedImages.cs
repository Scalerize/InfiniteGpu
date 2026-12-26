#if DISPATCH_REAL_PIPELINES
using System.Runtime.Versioning;
using System.Text.Json;
using InfiniteGPU.ClusterTests;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private sealed record ImageShard(int Position, int Count);
        private static readonly Func<AppDbContext, Guid, CancellationToken, Task<ImageShard>> SingleImageShard =
            EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken ct) =>
                db.Subtasks.AsNoTracking().Where(s => s.TaskId == id && s.Pipeline)
                    .Select(s => new ImageShard(s.ShardIndex, s.ShardCount)).Single());

        private async Task<(TensorRun Run, Dictionary<string, JsonElement> ImageRow)> SubmitImageRowsAsync(
            TemplateDefinition definition, string prompt, Dictionary<string, JsonElement>? plain = null,
            bool imageFirst = false, bool queued = false)
        {
            var template = await PublishAsync($"optional-{Guid.NewGuid():N}", definition);
            string path = $"/v1/templates/{template}";
            var slot = await PostAsync(_restricted, path + "/inputs", 200, new { field = "image", extension = "png" });
            var uploadId = await PutAsync(slot, Image);
            var media = new Dictionary<string, JsonElement>
            {
                ["image"] = JsonSerializer.SerializeToElement(new { uploadId }),
                ["prompt"] = JsonSerializer.SerializeToElement(prompt)
            };
            var run = plain == null ? new ModelRun(media, Version: 1) :
                new ModelRun(Items: imageFirst ? [media, plain] : [plain, media], Version: 1);
            var quote = await PostAsync(_restricted, path + "/quotes", 200, run);
            if (queued)
            {
                await DisconnectMediaAsync();
                var offline = await PostAsync(_restricted, path + "/quotes", 200, run);
                Require(quote.GetProperty("units").GetInt32() == offline.GetProperty("units").GetInt32() &&
                    Amount(quote, "maximumUsd") == Amount(offline, "maximumUsd"));
                quote = offline;
            }
            var accepted = run with
            {
                QuoteId = quote.GetProperty("quoteId").GetString(), MaxCostUsd = Amount(quote, "maximumUsd")
            };
            var ticket = await PostAsync(_restricted, path + "/runs", 202, accepted, Guid.NewGuid().ToString("N"));
            return (new(ticket.GetProperty("taskId").GetGuid(), TensorClient.Api, quote), media);
        }

        [SupportedOSPlatform("windows")]
        private async Task MixedImageRowsAsync(DirectoryInfo source, PipelineBundle catalog, TemplateDefinition form,
            Dictionary<string, JsonElement> plain, string imagePrompt, string textResult, string imageResult)
        {
            bool cooperative = form.Target == RunTarget.Network;
            int stages = cooperative ? 2 : 1;
            var definition = form with
            {
                MaxItems = 2, WorkerCount = stages,
                Partitioning = new() { Enabled = true, RequestedStageCount = stages, MicroBatchCount = 1 }
            };
            var model = new Checkpoint("optional", catalog.Repository, catalog.Revision, Present(form.Pipeline), true);
            var bundle = catalog.ForTask(model.Pipeline, 1);
            foreach (bool queued in cooperative ? new[] { true, false } : [false])
            foreach (bool imageFirst in new[] { false, true })
            {
                var (run, visual) = await SubmitImageRowsAsync(definition, imagePrompt, plain, imageFirst, queued);
                if (queued) await ReconnectMediaAsync(run.Id, 4 * GiB, maxWakeups: 2);
                if (cooperative) await CheckDecoderPlanAsync(run.Id, ExecutionPlanStatus.Running, true);
                var seen = new HashSet<bool>();
                int imageBytes = 0;
                for (int i = 0; i < (cooperative ? 1 : 2); ++i)
                {
                    var assignment = await NextAsync(run.Id);
                    var job = Present(JsonSerializer.Deserialize<PipelineParameters>(assignment.Work.Subtask.ParametersJson,
                        JsonSerializerOptions.Web));
                    bool hasImage = job.Inputs.ContainsKey("image");
                    Require(seen.Add(hasImage) && (!cooperative || hasImage));
                    var fields = new Dictionary<string, JsonElement>(hasImage ? visual : plain);
                    if (cooperative) fields.Remove("prompt");
                    if (hasImage)
                    {
                        int media = job.Pipeline.Limits?.MediaPromptTokens ?? 0;
                        int bytes = Present(plain["prompt"].GetString()).Length + imagePrompt.Length;
                        Require(media > 0 && run.Quote.GetProperty("units").GetInt32() == bytes + 64 + media &&
                            run.Quote.GetProperty("outputUnits").GetInt32() == 2);
                    }
                    var completed = await RunStageAsync(assignment, model, bundle, source, hasImage ? Image : null,
                        fields, hasImage ? "image" : null, stages, 0, 1);
                    if (cooperative) imageBytes = Present(completed.Response.Binary).Length;
                }

                if (cooperative)
                {
                    // The sole encoder keeps the image's original row number. The plain
                    // prompt reaches the same decoder group without any projected bytes.
                    await using var scope = app.Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var shard = await SingleImageShard(db, run.Id, ct);
                    Require(shard.Position == (imageFirst ? 0 : 1) && shard.Count == 2);
                    var job = await TensorCheckpoint.AssignmentAsync(db, run.Id, ct);
                    Require(imageBytes > 0 && job.SequenceCount == 2 && job.Workload.LeaderMediaFileBytes == imageBytes);
                    await RunGroupAsync(run.Id, Present(_fixtureHub), Present(catalog.Decoder));
                    await CheckDecoderPlanAsync(run.Id, ExecutionPlanStatus.Completed, false);
                }
                await CheckTensorReceiptAsync(run, form.Target, cooperative ? 3 : 2, 2);
                var rows = await ResultsAsync(_restricted, run.Id, 2);
                Require(rows[imageFirst ? 0 : 1].GetProperty("outputs").GetProperty("text").GetString() == imageResult);
                Require(rows[imageFirst ? 1 : 0].GetProperty("outputs").GetProperty("text").GetString() == textResult);
                Console.WriteLine($"PASS {form.Target} batch, image first = {imageFirst}, queued = {queued}, single-row results preserved.");
            }
        }
    }
}
#endif
