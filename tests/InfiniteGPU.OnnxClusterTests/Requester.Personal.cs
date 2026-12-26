using System.Net;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    private sealed record Accepted(Guid TaskId);

    private static TemplateDefinition Definition(ModelCase fixture, string modelUrl, PartitioningOptionsDto? partitioning) =>
        new("onnx", modelUrl,
            fixture.Files.Keys.Select(field => new ModelField(field, "binary", "npy")).ToArray(),
            fixture.Expected.Keys.Select(field => new ModelField(field, "binary", "npy")).ToArray(),
            Partitioning: partitioning, MaxItems: 1);

    // Mirror New request, including its separate validation, quote and idempotent submission.
    private async Task<Quote> SubmitPersonalAsync(ModelCase fixture, Guid taskId, string modelUrl,
        PartitioningOptionsDto? partitioning, Quote preview, CancellationToken ct)
    {
        const string personal = "/api/personal/model-runs";
        const string network = "/api/model-runs";
        var key = taskId.ToString("D");
        var inputs = new Dictionary<string, JsonElement>();
        foreach (var (field, bytes) in fixture.Files)
        {
            var url = await UploadAsync(taskId, Guid.NewGuid(), TaskUploadFileType.Input, field, "npy", bytes, ct);
            inputs.Add(field, JsonSerializer.SerializeToElement(url));
        }

        var definition = Definition(fixture, modelUrl, partitioning);
        var name = fixture.Name;
        var request = new { taskId, name, definition, run = new ModelRun(inputs) };
        var free = await ApiAsync<Quote>(personal + "/quote", request, ct);
        var paid = await ApiAsync<Quote>(network + "/quote", request, ct);
        Check(Usd(free.MaximumUsd) == 0 && !string.IsNullOrEmpty(free.QuoteId) &&
            paid with { QuoteId = null } == preview && !string.IsNullOrEmpty(paid.QuoteId) &&
            free with { QuoteId = null, MaximumUsd = preview.MaximumUsd } == preview,
            "a desktop quote used the wrong price or metering profile");

        object Body(Quote quote) => new
        {
            taskId, name, definition, run = request.run with { QuoteId = quote.QuoteId, MaxCostUsd = Usd(quote.MaximumUsd) }
        };
        async Task ConflictAsync(string path, Quote quote)
        {
            try { await ApiAsync<Accepted>(path, Body(quote), ct, replayKey: key); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict) { return; }
            throw new InvalidDataException("A quote or replay was accepted on a different execution target.");
        }

        // Even when the inputs and the account are identical, the target cannot be changed.
        await ConflictAsync(network, free);
        await ConflictAsync(personal, paid);
        var accepted = await ApiAsync<Accepted>(personal, Body(free), ct, replayKey: key);
        var replay = await ApiAsync<Accepted>(personal, Body(free), ct, replayKey: key);
        Check(accepted.TaskId == taskId && replay == accepted, "private replay changed the task");
        await ConflictAsync(network, paid);

        foreach (var source in new[] { "language", "onnx" })
        {
            var estimate = await ApiAsync<Quote>(TaskPath + "/training/quote",
                new { taskId = Guid.NewGuid(), source, maxTrainingSteps = 8 }, ct);
            Check(estimate is { Unit: "step", Units: 8, QuoteId.Length: > 0 } && Usd(estimate.MaximumUsd) == 0,
                "private training quote must retain the step limit and have no charge");
        }
        Console.WriteLine("PASS desktop private quote, replay, destination isolation, language and ONNX training quotes.");
        return free;
    }
}
