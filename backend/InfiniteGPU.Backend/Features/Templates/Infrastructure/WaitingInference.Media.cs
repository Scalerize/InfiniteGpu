using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed partial class WaitingInference
{
    private sealed record SourceRow(int Position, string Parameters);
    private sealed record SourceFields(Dictionary<string, JsonElement> Inputs);

    // Only a group consuming all prompts needs the ordered batch. Reuse the
    // original admission checks, without fetching input files or signed links.
    private static readonly Func<AppDbContext, Guid, string, int, IAsyncEnumerable<SourceRow>> MediaInputs =
        EF.CompileAsyncQuery((AppDbContext context, Guid task, string owner, int count) =>
            context.Subtasks.TagWith("Dispatch.WaitingMedia").AsNoTracking()
                .Where(s => s.TaskId == task && s.Task.UserId == owner && s.Task.Status == TaskState.Pending &&
                    s.Pipeline && !s.Cooperative && s.ShardCount == count && s.Status == SubtaskStatus.Pending &&
                    s.ExecutionStageId == null && s.DeviceId == null && s.PriorAttempts == 0 && !s.ExecutionLeases.Any())
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.Id).Take(count)
                .Select(s => new SourceRow(s.ShardIndex, s.Params)));

    private async Task<PipelineSchedule?> RefitMediaAsync(Entry row, WaitingPipelineSpec original, RunTarget target,
        PipelineCapacity snapshot, PipelineBundle checkpoint, CancellationToken ct)
    {
        var saved = original.DeferredPipeline;
        if (inspector == null || saved.Media == null || row.Count < 1 || row.Count > saved.Policy.MaxItems)
            return null;
        var items = new Dictionary<string, JsonElement>[row.Count];
        int next = 0;
        await foreach (var source in MediaInputs(db, row.Task, row.Owner, row.Count).WithCancellation(ct))
        {
            if (source.Position != next ||
                JsonSerializer.Deserialize<SourceFields>(source.Parameters, JsonSerializerOptions.Web)?.Inputs is not { } fields)
                return null;
            items[next++] = fields;
        }
        if (next != row.Count) return null;
        var input = new BoundInputs(items, saved.Sizes.MaxBinaryBytes, saved.Policy.InputPixels)
        {
            Waves = saved.Media.Waves, CompressedAudioFrames = saved.Policy.CompressedAudioFrames
        };
        return await inspector.RefitMediaAsync(row.Owner, row.Task, target, original, checkpoint, input,
            snapshot, row.Hourly, ct);
    }
}
