using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Domain;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Tasks.Infrastructure;

internal sealed class TaskResultStore(AppDbContext db) : ITaskResultStore
{
    private sealed record Source(Guid Id, int Index, int Count, bool Language, bool Training, bool Microbatch,
        int Expected, string? Value);
    private sealed record Report(Output[]? Outputs);
    private sealed record Output(string TensorName, InferencePayloadType PayloadType, JsonElement? Payload,
        string? FileUrl, string? Sha256, long? Bytes, TrainingCheckpointReportDto? Training);

    // TaskItems contains the authoritative output pointers for Hub runs, including audio assembly,
    // a shared language leader, and retries. ONNX template items point to their
    // compiler, so only terminal stages may supply the downloadable results.
    private static readonly Func<AppDbContext, string, Guid, IAsyncEnumerable<Source>> CompletedOutputs =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid id) =>
            d.Subtasks.TagWith("TaskResults.CompletedOutputs").Where(s =>
                s.TaskId == id && s.Task.UserId == owner && s.Task.User.IsActive && s.Task.Status == State.Completed &&
                s.Status == SubtaskStatus.Completed && s.ReplacedById == null &&
                (!s.Pipeline && !s.Cooperative && s.Task.Type == TaskType.Inference && s.ExecutionStage!.IsTerminal ||
                 s.Task.Items.Any(item => item.ResultSubtaskId == s.Id) &&
                     (s.Pipeline || s.Cooperative || !s.Task.ExecutionPlans.Any()) ||
                 !s.Task.Items.Any() && (
                     s.Cooperative && s.ShardIndex == 0 ||
                     !s.Cooperative && s.Task.Type == TaskType.Train && s.Id == s.Task.Subtasks
                         .Where(t => t.Status == SubtaskStatus.Completed && (t.BatchGroupId == null || t.ShardIndex == -1))
                         .OrderByDescending(t => t.CompletedAt).ThenByDescending(t => t.Id)
                         .Select(t => t.Id).FirstOrDefault() ||
                     !s.Cooperative && s.Task.Type == TaskType.Inference &&
                         (s.ExecutionStageId == null && !s.Task.ExecutionPlans.Any() || s.ExecutionStage!.IsTerminal))))
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.Id)
                .Select(s => new Source(s.Id, s.ShardIndex, s.ShardCount, s.Cooperative, s.Task.Type == TaskType.Train,
                    !s.Pipeline && !s.Cooperative && s.ExecutionStageId != null &&
                        s.ExecutionStage!.ExecutionPlan.MicroBatchCount > 1,
                    !s.Pipeline && !s.Cooperative && s.ExecutionStageId != null ? s.ShardCount :
                    d.TaskItems.Where(i => i.TaskId == id)
                        .Select(i => i.ResultSubtaskId ?? Guid.Empty).Distinct().Count(), s.ResultsJson)));

    public async Task<TaskResult[]> ReadAsync(string owner, Guid id, CancellationToken ct)
    {
        var items = new List<ResultItem>();
        int expected = 0;
        await foreach (var row in CompletedOutputs(db, owner, id).WithCancellation(ct))
        {
            expected = row.Expected;
            var outputs = JsonSerializer.Deserialize<Report>(row.Value ?? "{}", JsonSerializerOptions.Web)?.Outputs;
            if (outputs is not { Length: > 0 }) throw new InvalidDataException("No task output was recorded.");
            var files = outputs.Where(o => !row.Language || o.TensorName != "stage")
                .Select(o => ReadOutput(id, row, o)).ToArray();
            if (files.Length == 0) throw new InvalidDataException("No task output was recorded.");
            items.Add(new(row.Index, row.Count, row.Microbatch, row.Language && row.Training, files));
        }
        if (expected > 0 && items.Count != expected) throw new InvalidDataException("Incomplete task outputs.");
        return TaskResults.Build(items);
    }

    private static TaskResult ReadOutput(Guid id, Source row, Output field)
    {
        if (string.IsNullOrWhiteSpace(field.TensorName) ||
            field.Training is { Encoding: not TrainingCheckpointEncoding.Complete })
            throw new InvalidDataException("Invalid output metadata.");
        if (!string.IsNullOrWhiteSpace(field.FileUrl))
        {
            if (!ArtifactReference.TryParse(field.FileUrl, out var address) ||
                address.TaskId != id || address.SubtaskId != row.Id ||
                !(address.FileType == TaskUploadFileType.Output && address.InputName == field.TensorName ||
                  address.FileType == TaskUploadFileType.CheckpointShard && row.Training && address.InputName == "aggregate") ||
                address.FileExtension.Equals("igpa", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid task output reference.");
            return new(field.TensorName, address.FileExtension.ToLowerInvariant(), ResultKind.File,
                [new(address, field.Sha256 ?? field.Training?.CheckpointSha256, field.Bytes ?? field.Training?.CheckpointBytes)]);
        }
        if (field.Payload is not { } payload || field.PayloadType == InferencePayloadType.Binary)
            throw new InvalidDataException("Missing task output.");
        string text = payload.ValueKind == JsonValueKind.String ? payload.GetString()! : payload.GetRawText();
        return new(field.TensorName, field.PayloadType == InferencePayloadType.Text ? "txt" : "json",
            ResultKind.Inline, [], text);
    }
}
