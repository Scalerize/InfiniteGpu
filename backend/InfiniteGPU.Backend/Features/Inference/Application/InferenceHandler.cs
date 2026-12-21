using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Inference.Models;
using InfiniteGPU.Contracts.Models;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Inference.Application;

internal sealed record Submit(string Owner, Guid TaskId, string? Key, bool Batch,
    IReadOnlyList<SubmitInferenceRequest> Items, int WaitSeconds);
internal sealed record StagedInput(string BlobUri, string UploadUri, DateTimeOffset ExpiresAtUtc);

internal sealed class InferenceHandler(IInferenceStore store, TaskArtifactStorage storage,
    InferenceSignals signals, DispatchWakeup wakeup, IOptions<InferenceOptions> options, ILogger<InferenceHandler> logger)
{
    internal async Task<StagedInput> InputAsync(string owner, Guid taskId, string tensor, string extension, CancellationToken ct)
    {
        var definition = await store.DescribeAsync(owner, taskId, ct);
        if (!definition.Inputs.Any(x => x.TensorName == tensor && x.PayloadType == InferencePayloadType.Binary) ||
            extension is not { Length: > 0 and <= 16 } || !extension.All(char.IsAsciiLetterOrDigit))
            throw new InvalidRequest("Choose a binary tensor and a file extension without a leading dot.");
        var file = new ArtifactAddress(taskId, Guid.NewGuid(), TaskUploadFileType.Input, tensor, extension);
        if (!ArtifactReference.TryParse(file.ToString(), out _)) throw new InvalidRequest("Invalid input name.");
        var url = await storage.UploadAsync(file, owner, null, ct);
        return new StagedInput(file.ToString(), url.Uri.AbsoluteUri, url.Expires);
    }

    internal async Task<InferenceResponseDto> GetAsync(string owner, Guid id, CancellationToken ct)
    {
        var rows = await store.ReadAsync(owner, [id], ct);
        return rows.Length == 1 ? Response(owner, rows[0]) : throw new KeyNotFoundException();
    }

    internal async Task<InferenceBatchResponseDto> SubmitAsync(Submit command, CancellationToken ct)
    {
        var model = await store.DescribeAsync(command.Owner, command.TaskId, ct);
        var config = options.Value;
        var request = InferenceRequest.Create(model, command.Key, command.Batch, command.Items,
            config.MaxBodyMiB * 1048576, config.MaxBinaryFiles);
        long maxInputBytes = 0;
        if (request.Files.Length > 0)
        {
            var sizes = new long[request.Files.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, sizes.Length),
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
                async (i, token) => sizes[i] = await storage.SizeAsync(request.Files[i], command.Owner, token));
            var lengths = request.Files.Select((addr, i) => (addr, sizes[i])).ToDictionary(t => t.addr.ToString(), t => t.Item2);
            maxInputBytes = command.Items.Max(item => item.Bindings.Where(b => b.PayloadType == InferencePayloadType.Binary)
                .Sum(b => lengths[b.FileUrl!]));
        }

        var accepted = await store.QueueAsync(command.Owner, request, maxInputBytes, ct);
        logger.LogInformation("Inference {TaskId} accepted {Count} jobs. Replay {Replay}", command.TaskId,
            accepted.Ids.Length, accepted.Replay);
        using var listener = command.WaitSeconds > 0
            ? signals.TryListen(command.TaskId, accepted.Ids, config.MaxWaiters) : null;
        wakeup.Signal();

        Snapshot[] rows = [];
        if (listener != null || accepted.Replay)
        {
            rows = await store.ReadAsync(command.Owner, accepted.Ids, ct);
            if (listener != null && rows.Any(row => row.Status is not (SubtaskStatus.Failed or SubtaskStatus.Completed)))
            {
                foreach (var row in rows)
                    if (row.Status is SubtaskStatus.Failed or SubtaskStatus.Completed) listener.Acknowledge(row.Id);
                try { await listener.Completed.WaitAsync(TimeSpan.FromSeconds(command.WaitSeconds), ct); }
                catch (TimeoutException) { }
                rows = await store.ReadAsync(command.Owner, accepted.Ids, ct);
            }
        }

        var lookup = rows.ToDictionary(row => row.Id);
        return new InferenceBatchResponseDto
        {
            BatchId = accepted.Batch ?? accepted.Ids[0], RequestId = request.Key,
            Items = accepted.Ids.Select(id => lookup.TryGetValue(id, out var value) ? Response(command.Owner, value)
                : new InferenceResponseDto { Id = id }).ToArray()
        };
    }

    private InferenceResponseDto Response(string owner, Snapshot row)
    {
        if (row.Status == SubtaskStatus.Failed)
            return new InferenceResponseDto
            {
                Id = row.Id, State = InferenceResponseState.Failed, Error = row.Failure ?? "Inference failed."
            };
        if (row.Status != SubtaskStatus.Completed) return new InferenceResponseDto { Id = row.Id };

        JsonNode? data = null;
        if (!string.IsNullOrWhiteSpace(row.Results))
        {
            try { data = JsonNode.Parse(row.Results); }
            catch (JsonException) { data = JsonValue.Create(row.Results); }
        }
        // Mint scoped read-only URLs here. Never place signatures in persisted results or forward the API key.
        if (data is JsonObject result && result["outputs"] is JsonArray outputs)
        {
            foreach (var entry in outputs.OfType<JsonObject>())
            {
                if (entry["fileUrl"] is not JsonValue url || !url.TryGetValue<string>(out string? value) ||
                    !ArtifactReference.TryParse(value, out var file)) continue;
                if (file.TaskId != row.TaskId || file.SubtaskId != row.Id || file.FileType != TaskUploadFileType.Output ||
                    row.LeaseId is null) throw new InvalidDataException("Output does not match the producing lease.");
                entry["fileUrl"] = storage.Read(file, owner, row.LeaseId).AbsoluteUri;
            }
        }
        return new InferenceResponseDto { Id = row.Id, State = InferenceResponseState.Success, Data = data };
    }
}
