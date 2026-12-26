using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    private sealed record StudioId(Guid Id);
    private sealed record StudioRun(Guid TaskId, Guid Studio, string Path);

    private async Task<StudioRun> SubmitStudioAsync(ModelCase fixture, string modelUrl, Quote preview,
        CancellationToken ct)
    {
        var definition = Definition(fixture, modelUrl, null) with { Target = RunTarget.Mixed };
        var saved = await ApiAsync<StudioId>("/api/studios", new { name = fixture.Name, definition }, ct);
        var path = $"/api/studios/{saved.Id:D}/conversations";
        var thread = await ApiAsync<StudioId>(path, new { title = fixture.Name }, ct);
        path += $"/{thread.Id:D}";
        var inputs = new Dictionary<string, JsonElement>();
        foreach (var (field, bytes) in fixture.Files)
        {
            string url = await UploadAsync(saved.Id, Guid.NewGuid(), TaskUploadFileType.Input, field, "npy", bytes, ct);
            inputs.Add(field, JsonSerializer.SerializeToElement(url));
        }
        var request = new { requestId = Guid.NewGuid(), position = 0, inputs };
        var quote = await ApiAsync<Quote>(path + "/quote", request, ct);
        Check(quote.QuoteId != null && quote.MaximumUsd == preview.MaximumUsd, "invalid mixed Studio quote");
        var accepted = await ApiAsync<Accepted>(path + "/turns", new
            { request.requestId, request.position, inputs, quote.QuoteId }, ct);
        return new(accepted.TaskId, saved.Id, path);
    }

    private async Task VerifyStudioAsync(StudioRun studio, SubtaskDto terminal, CancellationToken ct)
    {
        var result = await ApiAsync<RunResult>($"{studio.Path}/turns/{studio.TaskId:D}", null, ct);
        Check(result is { Terminal: true, Synthetic: false, Items.Length: 1 } && result.TaskId == studio.TaskId,
            "missing Studio response");
        foreach (var output in terminal.OutputArtifacts)
        {
            var file = result.Items.Single().Outputs[output.TensorName];
            Check(_artifacts.IsStorage(file.Url), "Studio output must use local storage");
            TensorCodec.Verify(await _http.GetByteArrayAsync(file.Url, ct), output.Sha256);
        }
        Console.WriteLine("PASS Studio quote, mixed execution and completed turn with signed NPY outputs.");
    }
}
