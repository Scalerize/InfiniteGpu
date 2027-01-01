using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Contracts.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.OpenAI.Infrastructure;

internal sealed class CompletionAdmission(LanguageTaskHandler languages, AppDbContext db, IOptions<InferenceOptions> limits,
    RunContext run, CompletionStore store)
{
    // Bounded check for asynchronous submissions. Existing IDs must remain retrievable when full.
    internal static readonly Func<AppDbContext, string, Guid, int, CancellationToken, Task<bool>> AtCapacity =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid job, int skip, CancellationToken ct) =>
            d.Tasks.AsNoTracking().Where(t => t.UserId == owner && t.SubmissionSha256 != null &&
                    (t.Status == TaskState.Pending || t.Status == TaskState.Assigned || t.Status == TaskState.InProgress) &&
                    t.Type == TaskType.Inference &&
                    t.Subtasks.Any(s => s.Cooperative && s.ShardIndex == 0) &&
                    !d.Tasks.Any(other => other.Id == job && other.UserId == owner))
                .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Skip(skip).Any());

    public async Task<CompletionTicket> SubmitAsync(CompletionInput input, CancellationToken ct)
    {
        // A pending ticket may have finished between the initial lookup and installing the
        // feed. Recheck it without reloading the prompt or opening another reservation.
        if (input.Replay is { } replay)
        {
            var current = replay.Terminal ? replay : await store.TicketAsync(input.Id, input.Access, input.Chat, ct);
            return current with { PreviouslyDetached = input.Detached };
        }
        var owner = input.Access.Owner;
        run.KeyId = input.Access.KeyId;
        run.Ceiling = input.MaxCostUsd;
        if (input.Policy != null)
            run.ToolPolicyJson = JsonSerializer.Serialize(input.Policy, JsonSerializerOptions.Web);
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
    private sealed record Row(string Name, DateTime CreatedAt, TaskState Status, string? Output, string? Policy);
    private sealed record ReplayRow(Guid Id, string Name, string Digest, DateTime CreatedAt, TaskState Status);

    // Probe at most two primary keys. An existing scoped ID takes precedence. Jobs created
    // before per-key billing are only visible to credentials that existed at that point.
    private static readonly Func<AppDbContext, Guid, Guid, string, Guid, CancellationToken, Task<ReplayRow?>> Replay =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, Guid historical, string owner, Guid keyId, CancellationToken ct) =>
            d.Tasks.AsNoTracking().Where(t => (t.Id == job || t.Id == historical) && t.UserId == owner && t.User.IsActive &&
                    t.SubmissionSha256 != null && t.Name != null && t.TemplateId == null && t.Type == TaskType.Inference &&
                    (t.Id == job && t.BillingKeyId == keyId ||
                        t.Id == historical && t.BillingKeyId == null && t.PricingJson == null && d.ApiKeys.Any(k =>
                            k.Id == keyId && k.UserId == owner && k.IsActive && !k.TemplatesOnly &&
                            k.CreatedAtUtc <= t.CreatedAt)))
                .OrderByDescending(t => t.Id == job)
                .Select(t => new ReplayRow(t.Id, t.Name!, t.SubmissionSha256!, t.CreatedAt, t.Status))
                .FirstOrDefault());

    // Every API job has one leader. Do not select provider identifiers, prompt, credentials, or
    // per-stage receipts, regardless of how many workers generated the answer.
    private static readonly Func<AppDbContext, Guid, string, Guid, bool, CancellationToken, Task<Row?>> Load =
        EF.CompileAsyncQuery((AppDbContext d, Guid job, string owner, Guid keyId, bool includeOutput, CancellationToken ct) =>
            d.Subtasks.AsNoTracking().Where(s => s.TaskId == job && s.Cooperative && s.ShardIndex == 0 &&
                    (s.Task.BillingKeyId == keyId ||
                        s.Task.BillingKeyId == null && s.Task.PricingJson == null && d.ApiKeys.Any(k =>
                            k.Id == keyId && k.UserId == owner && k.IsActive && !k.TemplatesOnly &&
                            k.CreatedAtUtc <= s.Task.CreatedAt)) &&
                    s.Task.SubmissionSha256 != null && s.Task.UserId == owner && s.Task.User.IsActive &&
                    s.Task.Type == TaskType.Inference && s.Task.TemplateId == null && s.Task.Name != null)
                .Select(s => new Row(s.Task.Name!, s.Task.CreatedAt, s.Task.Status,
                    includeOutput && s.Task.Status == TaskState.Completed ? s.ResultsJson : null,
                    includeOutput && s.Task.Status == TaskState.Completed ? s.Task.ToolPolicyJson : null))
                .SingleOrDefault());

    private static CompletionTicket Ticket(Guid job, bool chat, Row? row)
    {
        var prefix = chat ? CompletionInput.ChatPrefix : CompletionInput.TextPrefix;
        if (row == null || !row.Name.StartsWith(prefix, StringComparison.Ordinal)) throw CompletionError.Missing();
        return new CompletionTicket(job, chat, row.Name[prefix.Length..], row.CreatedAt, row.Status);
    }

    internal async Task<CompletionInput> ResolveReplayAsync(CompletionInput input, CancellationToken ct)
    {
        if (input.HistoricalId is not Guid oldId) return input;
        var row = await Replay(db, input.Id, oldId, input.Access.Owner, input.Access.KeyId, ct);
        if (row == null) return input;
        var prefix = input.Chat ? CompletionInput.ChatPrefix : CompletionInput.TextPrefix;
        if (row.Id == oldId && !row.Name.StartsWith(prefix, StringComparison.Ordinal)) return input;
        if (row.Digest != input.Digest || row.Name != input.Command.Name) throw CompletionError.Conflict();
        return input with { Replay = new(row.Id, input.Chat, input.Command.Model, row.CreatedAt, row.Status) };
    }

    internal async Task<CompletionTicket> TicketAsync(Guid job, CompletionAccess access, bool chat, CancellationToken ct) =>
        Ticket(job, chat, await Load(db, job, access.Owner, access.KeyId, false, ct));

    internal async Task<StoredCompletion> ReadAsync(Guid job, CompletionAccess access, bool chat, CancellationToken ct)
    {
        var row = await Load(db, job, access.Owner, access.KeyId, true, ct) ?? throw CompletionError.Missing();
        var ticket = Ticket(job, chat, row);
        return new(ticket, row.Status switch
        {
            TaskState.Completed => Decode(ticket, row.Output ?? throw new InvalidDataException("Missing generation."), row.Policy),
            TaskState.Failed => throw new CompletionError(409, "execution_failed",
                "The calculation was cancelled or failed. Start a new request to try again."),
            _ => null
        });
    }

    private static CompletionResult Decode(CompletionTicket ticket, string output, string? policy)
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
        if (policy == null) return new CompletionResult(ticket, texts, usage);
        if (!ticket.Chat || JsonSerializer.Deserialize<ToolPolicy>(policy, JsonSerializerOptions.Web) is not
            { Version: ToolProtocol.Version } tools)
            throw new InvalidDataException("Unsupported stored tool policy.");
        var calls = ToolProtocol.Extract(ticket.Job, texts[0], usage.FinishReasons[0], tools.Tools, tools.Choice, tools.Parallel);
        return new CompletionResult(ticket, calls == null ? texts : [""], usage, calls);
    }
}
