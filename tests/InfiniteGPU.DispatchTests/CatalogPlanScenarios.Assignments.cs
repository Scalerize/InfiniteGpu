using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed record CatalogPlan(Guid Step, string Spec, string Parameters, string? Model, string? Price,
        decimal Maximum, long Ram, long Disk, long FirstStage, bool Personal, bool Mixed, Guid? Key, bool Synthetic);

    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<CatalogPlan?>> ReadCatalogPlan =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, CancellationToken token) =>
            db.Subtasks.AsNoTracking().Where(s => s.TaskId == id && s.Task.UserId == Requester && s.Pipeline &&
                s.Task.Type == TaskType.Inference && s.Task.Status == TaskState.Pending && s.Task.ChargedUsd == null &&
                s.Status == SubtaskStatus.Pending && !s.Cooperative && s.DeviceId == null && s.Task.Items.Count() == 1 &&
                s.OnnxModelBlobUri == s.Task.OnnxModelBlobUri && !s.ExecutionLeases.Any())
            .Select(s => new CatalogPlan(s.Id, s.ExecutionSpecJson, s.Params, s.OnnxModelBlobUri, s.Task.PricingJson,
                s.Task.EstimatedCost, s.Task.RequiredRamBytes, s.Task.RequiredDiskBytes, s.RequiredRamBytes,
                s.Task.Personal, s.Task.Mixed, s.Task.BillingKeyId, s.Task.Synthetic)).SingleOrDefault());

    private sealed partial class FileScenarios
    {
        private async Task<(CatalogPlan Row, FrozenPrice Price, PipelineSpec Spec)> ReadCatalogAdmissionAsync(
            AppDbContext db, Guid id, ModelSignature signature, QuoteDto quote, RunTarget target, Guid? key)
        {
            var row = Present(await ReadCatalogPlan(db, id, ct));
            Require(row.Personal == (target == RunTarget.Personal) && row.Mixed == (target == RunTarget.Mixed) &&
                row.Key == key && row.Synthetic == key.HasValue && row.FirstStage > 0 && row.Ram >= row.FirstStage &&
                row.Disk > 0 && row.Model == ComponentSelection.Uri(signature.Model, Present(signature.Revision),
                    signature.ComponentPins, signature.Adapter));
            var price = FrozenPrice.Restore(Present(row.Price));
            Require(price.Profile == (row.Ram > RateCard.StandardMemoryPerItem ? "memory" : "cpu") &&
                price.Profile == quote.Profile && price.Unit == quote.Unit && price.Limit == 1 && price.RamBytes == row.Ram &&
                price.VideoBytes == 0 && price.Rates.Version == quote.RateVersion &&
                price.Maximum == row.Maximum && FrozenPrice.Usd(price.Maximum) == quote.MaximumUsd &&
                (row.Personal ? row.Maximum == 0 : row.Maximum > 0));
            var stored = Present(JsonSerializer.Deserialize<PipelineSpec>(row.Spec, JsonSerializerOptions.Web));
            var worker = Present(JsonSerializer.Deserialize<PipelineParameters>(row.Parameters, JsonSerializerOptions.Web));
            Require(stored.RunMode == "pipeline" && stored.Pipeline.Runtime == signature.Runtime);
            CheckCatalogOperation(signature, stored.Pipeline);
            CheckCatalogOperation(signature, worker.Pipeline);
            Require(signature.Inputs.Where(f => !f.Optional).All(f => worker.Inputs.ContainsKey(f.Name)));
            if (worker.Inputs.TryGetValue("image", out var image))
                Require(ArtifactReference.TryParse(image.GetString(), out var file) &&
                    file is { FileType: TaskUploadFileType.Input, InputName: "image", FileExtension: "png" } &&
                    worker.Pipeline.Limits?.InputPixels == 1);
            if (worker.Inputs.TryGetValue("prompt", out var prompt))
                Require(!string.IsNullOrWhiteSpace(prompt.GetString()));
            return (row, price, stored);
        }

        private async Task CancelCatalogFormAsync(Guid id) =>
            Require((await PostAsync(_owner, $"/api/tasks/{id}/cancel", 200, new { })).GetProperty("cancelled").GetBoolean());

        private async Task CheckCatalogPlanAsync(AppDbContext db, Guid id, ModelSignature signature, QuoteDto quote,
            RunTarget target, Guid? key)
        {
            var (row, price, stored) = await ReadCatalogAdmissionAsync(db, id, signature, quote, target, key);
            if (key.HasValue)
                await PostAsync(_general, $"/v1/runs/{id}/cancel", 200, new { });
            else
                await CancelCatalogFormAsync(id);
            Require(await TestQueries.State(db, row.Step, ct) is { Parent: TaskState.Failed, Status: SubtaskStatus.Failed,
                Leases: 0, Earnings: 0, Debits: 0, Device: null, Retry: false });
            Console.WriteLine($"  PASS {signature.Pipeline} {(key.HasValue ? "key" : target.ToString())} " +
                $"{signature.Runtime} {signature.ComponentPins?.Count ?? 0} pins, {price.Profile} USD {quote.MaximumUsd}, " +
                $"peak={row.Ram} first={row.FirstStage} disk={row.Disk} queued={stored.AwaitingCapacity}, replayed and cancelled");
        }

        private static void CheckCatalogOperation(ModelSignature signature, PipelineJob job)
        {
            Require(job.Model == signature.Model && job.Revision == signature.Revision &&
                job.Pipeline == signature.Pipeline && job.ModelBytes == signature.ModelBytes &&
                job.Runtime == signature.Runtime && job.Inputs.SequenceEqual(signature.Inputs) &&
                job.Outputs.SequenceEqual(signature.Outputs) && job.Adapter == signature.Adapter &&
                (job.ComponentPins?.Count ?? 0) == (signature.ComponentPins?.Count ?? 0));
            var pins = job.ComponentPins ?? new Dictionary<string, string>();
            ComponentSelection.Check(signature.ComponentPins, pins, signature.Adapter, job.Adapter);
            var limits = Present(job.Limits);
            Require(pins.All(p => p.Value.Length > 0 && limits.PinnedComponents.TryGetValue(p.Key, out string? exact) &&
                exact == p.Value));
            if (job.Adapter != null)
                Require(ComponentSelection.Pinned(job.Adapter, job.ComponentPins, limits.PinnedComponents));
        }
    }
}
