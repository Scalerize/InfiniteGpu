using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Status = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    private sealed record Key(Guid Id, string Secret)
    {
        public override string ToString() => nameof(Key);
    }
    private sealed record KeyScope(Guid KeyId, bool TemplatesOnly, bool Synthetic);
    private sealed record Saved(Guid Id, int Revision, int Version);
    private sealed record Publication(Guid Id, int Revision, string State);
    private sealed record Signature(Guid Id, int Version, string Source, ModelField[] Inputs, ModelField[] Outputs, int MaxItems);
    private sealed record Slot(Guid UploadId, Uri UploadUrl, long MaxBytes, int Version, string Method,
        Dictionary<string, string> Headers);
    private sealed record Ticket(Guid TaskId, Guid TemplateId, int TemplateVersion, bool Synthetic,
        string MaximumUsd, string Location, bool Replayed);
    private sealed record TemplateRun(Guid TaskId, Guid TemplateId, int Version, Key Key);
    private sealed record FileResult(Uri Url, string Format);
    private sealed record ResultItem(int Index, Dictionary<string, FileResult> Outputs);
    private sealed record RunResult(Guid TaskId, Guid TemplateId, int TemplateVersion, Status Status,
        bool Terminal, bool Synthetic, string MaximumUsd, string ChargedUsd, ResultItem[] Items, int? Next);

    private async Task<TemplateRun> SubmitTemplateAsync(ModelCase fixture, string modelUrl,
        PartitioningOptionsDto partitioning, Quote preview, CancellationToken ct)
    {
        var key = await ApiAsync<Key>("/api/keys",
            new { name = "ONNX cluster test", templatesOnly = true, synthetic = true }, ct);
        var scope = await ApiAsync<KeyScope>("/v1/key", null, ct, key.Secret);
        Check(key.Id != Guid.Empty && scope.KeyId == key.Id && scope.TemplatesOnly && scope.Synthetic,
            "a synthetic template-only key is required");
        var definition = new TemplateDefinition("onnx", modelUrl,
            fixture.Files.Keys.Select(field => new ModelField(field, "binary", "npy")).ToArray(),
            fixture.Expected.Keys.Select(field => new ModelField(field, "binary", "npy")).ToArray(),
            Partitioning: partitioning, MaxItems: 1);
        var saved = await ApiAsync<Saved>("/api/request-templates",
            new { name = fixture.Name, keyId = key.Id, definition }, ct);
        var published = await ApiAsync<Publication>($"/api/request-templates/{saved.Id:D}/publish",
            new { keyId = key.Id, saved.Version, saved.Revision }, ct);
        var reference = $"/v1/templates/{saved.Id:D}";
        var signature = await ApiAsync<Signature>(reference, null, ct, key.Secret);
        Check(saved.Version == 1 && published.Id == saved.Id && published.State == "Published" &&
            signature is { Source: "onnx", MaxItems: 1 } && signature.Id == saved.Id && signature.Version == saved.Version &&
            signature.Inputs.SequenceEqual(definition.Inputs) && signature.Outputs.SequenceEqual(definition.Outputs),
            "published template differs from the ONNX signature");

        var inputs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (field, bytes) in fixture.Files)
        {
            var slot = await ApiAsync<Slot>($"{reference}/inputs",
                new { field, extension = "npy", saved.Version }, ct, key.Secret);
            Check(slot.Method == "PUT" && slot.Headers.GetValueOrDefault("x-ms-blob-type") == "BlockBlob" &&
                slot.MaxBytes >= bytes.Length && slot.UploadId != Guid.Empty && slot.Version == saved.Version,
                "invalid template upload ticket");
            await PutBlobAsync(slot.UploadUrl, bytes, ct);
            inputs.Add(field, JsonSerializer.SerializeToElement(new { uploadId = slot.UploadId }));
        }

        var run = new ModelRun(inputs, Version: saved.Version);
        var quote = await ApiAsync<Quote>($"{reference}/quotes", run, ct, key.Secret);
        Check(!string.IsNullOrWhiteSpace(quote.QuoteId) && quote with { QuoteId = null } == preview,
            "template and desktop quotes differ");
        var accepted = run with { QuoteId = quote.QuoteId, MaxCostUsd = Usd(quote.MaximumUsd) };
        string replayKey = Guid.NewGuid().ToString("N");
        var ticket = await ApiAsync<Ticket>($"{reference}/runs", accepted, ct, key.Secret, replayKey);
        var replay = await ApiAsync<Ticket>($"{reference}/runs", accepted, ct, key.Secret, replayKey);
        Check(ticket.TaskId != Guid.Empty && ticket.TaskId != saved.Id && ticket.TemplateId == saved.Id &&
            ticket.TemplateVersion == saved.Version && ticket.MaximumUsd == quote.MaximumUsd &&
            ticket.Location == $"/v1/runs/{ticket.TaskId:D}" && ticket.Synthetic && !ticket.Replayed &&
            replay == ticket with { Replayed = true }, "template replay created a second run or changed its quote");
        return new TemplateRun(ticket.TaskId, saved.Id, saved.Version, key);
    }

    private async Task VerifyApiResultsAsync(TemplateRun api, SubtaskDto[] batches, Receipt receipt, CancellationToken ct)
    {
        var reference = $"/v1/runs/{api.TaskId:D}";
        var summary = await ApiAsync<RunResult>(reference, null, ct, api.Key.Secret);
        Check(summary is { Status: Status.Completed, Terminal: true, Synthetic: true, Next: null } &&
            summary.TaskId == api.TaskId && summary.TemplateId == api.TemplateId && summary.TemplateVersion == api.Version &&
            summary.MaximumUsd == receipt.MaximumUsd && summary.ChargedUsd == receipt.ChargedUsd &&
            summary.Items.Length == batches.Length, "unexpected public run, cost or number of terminal microbatches");

        int files = 0;
        for (int i = 0; i < batches.Length; i++)
        {
            var item = summary.Items[i];
            Check(item.Index == i && item.Outputs.Count == batches[i].OutputArtifacts.Count,
                "missing or reordered API tensors");
            foreach (var output in batches[i].OutputArtifacts)
            {
                var file = item.Outputs[output.TensorName];
                Check(file.Format == "npy" && _artifacts.IsStorage(file.Url) && output.Sha256?.Length == 64,
                    "invalid API output ticket or digest");
                // No key or owner JWT crosses into storage. The desktop bytes were checked against CPU inference.
                var bytes = await _http.GetByteArrayAsync(file.Url, ct);
                TensorCodec.Verify(bytes, output.Sha256);
                files++;
            }
        }
        var apiReceipt = await ApiAsync<Receipt>($"{reference}/receipt", null, ct, api.Key.Secret);
        Check(apiReceipt.Synthetic && apiReceipt.TemplateId == api.TemplateId && apiReceipt.Version == api.Version &&
            SameReceipt(receipt, apiReceipt), "the API and desktop receipts differ");
        Console.WriteLine($"PASS synthetic template key, published ONNX signature, quote, idempotent run, " +
            $"{files} signed NPY outputs and matching API/desktop receipts.");
    }
}
