using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.OpenAI.Infrastructure;

internal sealed class CompletionAdmission(LanguageTaskHandler languages, AppDbContext db, IOptions<InferenceOptions> limits)
{
    // Bounded check for asynchronous submissions. Existing IDs must remain retrievable when full.
    internal static readonly Func<AppDbContext, string, Guid, int, CancellationToken, Task<bool>> AtCapacity =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid job, int skip, CancellationToken ct) =>
            d.Tasks.AsNoTracking().Where(t => t.UserId == owner && t.SubmissionSha256 != null &&
                    (t.Status == TaskState.Pending || t.Status == TaskState.InProgress) && t.Type == TaskType.Inference &&
                    t.Subtasks.Any(s => s.Cooperative && s.ShardIndex == 0) &&
                    !d.Tasks.Any(other => other.Id == job && other.UserId == owner))
                .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Skip(skip).Any());

    public async Task<CompletionTicket> SubmitAsync(CompletionInput input, string owner, CancellationToken ct)
    {
        if (input.Detached && await AtCapacity(db, owner, input.Id, limits.Value.MaxWaiters - 1, ct))
            throw CompletionError.Busy();
        var (job, replayed) = await languages.AdmitAsync(input.Command, owner, input.Digest, ct);
        return new(job.Id, input.Chat, input.Command.Model, job.CreatedAt, job.Status)
        {
            PreviouslyDetached = input.Detached && replayed
        };
    }
}

internal sealed record StoredCompletion(CompletionTicket Ticket, CompletionResult? Result);

internal sealed class CompletionStore(AppDbContext db)
{
    private sealed record Row(string Name, DateTime CreatedAt, TaskState Status, string? Output);

    // Every API job has one leader. Do not select provider identifiers, prompt, credentials, or
    // per-stage receipts, regardless of how many workers generated the answer.
    private static readonly Func<AppDbContext, Guid, string, bool, CancellationToken, Task<Row?>> Load =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner, bool includeOutput, CancellationToken ct) =>
            d.Subtasks.AsNoTracking().Where(s => s.TaskId == job && s.Cooperative && s.ShardIndex == 0 &&
                    s.Task.SubmissionSha256 != null && s.Task.UserId == owner && s.Task.User.IsActive &&
                    s.Task.Type == TaskType.Inference && s.Task.Name != null)
                .Select(s => new Row(s.Task.Name!, s.Task.CreatedAt, s.Task.Status,
                    includeOutput && s.Task.Status == TaskState.Completed ? s.ResultsJson : null))
                .SingleOrDefault());

    private static CompletionTicket Ticket(Guid job, bool chat, Row? row)
    {
        var prefix = chat ? CompletionInput.ChatPrefix : CompletionInput.TextPrefix;
        if (row == null || !row.Name.StartsWith(prefix, StringComparison.Ordinal)) throw CompletionError.Missing();
        return new CompletionTicket(job, chat, row.Name[prefix.Length..], row.CreatedAt, row.Status);
    }

    internal async Task<CompletionTicket> TicketAsync(Guid job, string owner, bool chat, CancellationToken ct) =>
        Ticket(job, chat, await Load(db, job, owner, false, ct));

    internal async Task<StoredCompletion> ReadAsync(Guid job, string owner, bool chat, CancellationToken ct)
    {
        var row = await Load(db, job, owner, true, ct) ?? throw CompletionError.Missing();
        var ticket = Ticket(job, chat, row);
        return new(ticket, row.Status switch
        {
            TaskState.Completed => Decode(ticket, row.Output ?? throw new InvalidDataException("Missing generation.")),
            TaskState.Failed => throw new CompletionError(409, "execution_failed",
                "The calculation was cancelled or failed. Start a new request to try again."),
            _ => null
        });
    }

    private static CompletionResult Decode(CompletionTicket ticket, string output)
    {
        using var root = JsonDocument.Parse(output);
        string[]? texts = null;
        GenerationUsage? usage = null;
        foreach (var item in root.RootElement.GetProperty("outputs").EnumerateArray())
        {
            var name = item.GetProperty("tensorName").GetString();
            var value = item.GetProperty("payload").GetString() ?? throw new InvalidDataException("Missing output.");
            if (name == "stage")
            {
                using var stage = JsonDocument.Parse(value);
                usage = stage.RootElement.GetProperty("usage").Deserialize<GenerationUsage>(JsonSerializerOptions.Web);
            }
            else if (name == "text") texts = [value];
            else if (name == "texts") texts = JsonSerializer.Deserialize<string[]>(value);
        }
        if (texts is not { Length: > 0 } || ticket.Chat && texts.Length != 1 || texts.Any(t => t == null) ||
            usage == null || usage.PromptTokens < texts.Length || usage.GeneratedTokens?.Length != texts.Length ||
            usage.FinishReasons?.Length != texts.Length || usage.GeneratedTokens.Any(n => n is < 1 or > 8192) ||
            usage.FinishReasons.Any(reason => reason is not ("stop" or "length")))
            throw new InvalidDataException("Inconsistent stored generation.");
        return new CompletionResult(ticket, texts, usage);
    }
}
