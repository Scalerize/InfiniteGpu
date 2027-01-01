using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using Microsoft.EntityFrameworkCore;
using State = InfiniteGPU.Contracts.Models.TaskStatus;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Studio;

internal sealed record StudioChange(string Action, int Revision, string? Name);
internal sealed record ConversationChange(string? Title, bool Archive = false);
internal sealed record StudioRequest(Guid RequestId, int Position, Dictionary<string, JsonElement> Inputs, string? QuoteId,
    string[]? EnabledTools = null, ToolResponse? ToolResponse = null);

internal sealed class StudioService(AppDbContext db, TimeProvider time, RunContext scope, ModelRuns runs,
    RunResults results, TaskArtifactStorage storage, Microsoft.Extensions.Options.IOptions<Language.Domain.LanguageOptions> language)
{
    private sealed record TurnRow(Guid RequestId, string InputsJson, List<string> Artifacts, bool ContextTrimmed,
        Guid TaskId, State Status, DateTime CreatedAt, Guid RootTaskId, bool Stopped, int StepCount, decimal TotalUsd);

    // History signs new links. Verify both owners again at the point where references are read.
    private static readonly Func<AppDbContext, string, Guid, Guid, IAsyncEnumerable<TurnRow>> Turns =
        EF.CompileAsyncQuery((AppDbContext context, string owner, Guid studio, Guid conversation) =>
            context.StudioTurns.TagWith("Studio.History").Where(t => t.ConversationId == conversation &&
                    t.Conversation.TemplateId == studio && !t.Conversation.Archived &&
                    t.Conversation.Studio.UserId == owner && t.Conversation.Studio.Kind == TemplateKind.Studio &&
                    t.Conversation.Studio.State != TemplateState.Archived && t.Task.UserId == owner && t.Task.User.IsActive)
                .OrderBy(t => t.Position).Select(t => new TurnRow(t.RequestId, t.InputsJson, t.Artifacts,
                    t.ContextTrimmed, t.LatestTaskId ?? t.TaskId, t.LatestTaskId == null ? t.Task.Status : t.LatestTask!.Status,
                    t.Task.CreatedAt, t.TaskId, t.Stopped,
                    t.LatestTaskId == null ? 1 : context.Tasks.Count(x => x.ToolRootId == t.TaskId && x.UserId == owner),
                    t.LatestTaskId == null ? t.Task.ChargedUsd ?? 0 :
                        context.Tasks.Where(x => x.ToolRootId == t.TaskId && x.UserId == owner).Sum(x => x.ChargedUsd ?? 0))));

    private static readonly Func<AppDbContext, string, Guid, Guid, Guid, CancellationToken, Task<bool?>> TaskAccess =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid studio, Guid thread, Guid task, CancellationToken ct) =>
            (from x in d.Tasks
             join t in d.StudioTurns on (x.ToolRootId ?? x.Id) equals t.TaskId
             where x.Id == task && x.UserId == user && x.User.IsActive && x.BillingKeyId == null &&
                x.TemplateId == studio && t.ConversationId == thread &&
                    t.Conversation.Studio.UserId == user && t.Conversation.TemplateId == studio &&
                    !t.Conversation.Archived && t.Conversation.Studio.Kind == TemplateKind.Studio &&
                    t.Conversation.Studio.State != TemplateState.Archived
             select (bool?)(!t.Stopped && (t.LatestTaskId ?? t.TaskId) == task &&
                 t.Conversation.Studio.State == TemplateState.Published &&
                 t.Conversation.Version == t.Conversation.Studio.PublishedVersion)).SingleOrDefault());

    private sealed record ExchangeRow(string Inputs, string? Output, bool Cooperative, string? Policy);
    private static readonly Func<AppDbContext, string, Guid, IAsyncEnumerable<ExchangeRow>> Recent =
        EF.CompileAsyncQuery((AppDbContext d, string owner, Guid conversation) =>
            (from t in d.StudioTurns
             join job in d.Tasks on (t.LatestTaskId ?? t.TaskId) equals job.Id
             where t.ConversationId == conversation && !t.Stopped && t.Conversation.Studio.UserId == owner &&
                 job.UserId == owner && job.Status == State.Completed && job.BillingKeyId == null
             from s in job.Subtasks.Where(s => s.ShardIndex == 0 && s.Status == SubtaskStatus.Completed &&
                 (s.ExecutionStageId == null && !job.ExecutionPlans.Any() || s.ExecutionStage!.IsTerminal))
                 .OrderBy(s => s.Id).Take(1)
             orderby t.Position descending
             select new ExchangeRow(t.InputsJson, s.ResultsJson, s.Cooperative, job.ToolPolicyJson)).Take(17));

    private sealed record Previous(string Digest, Guid RootId, Guid TaskId, bool Stopped, int Position);
    private sealed record ThreadInfo(int Version, int Count, int? PublishedVersion, TemplateState State,
        Previous? Previous, bool Pending, Guid? LastToolTask);
    private static readonly Func<AppDbContext, string, Guid, Guid, Guid, CancellationToken, Task<ThreadInfo?>> Current =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid studio, Guid conversation, Guid request, CancellationToken ct) =>
            d.StudioConversations.Where(c => c.Id == conversation && c.TemplateId == studio && !c.Archived &&
                c.Studio.UserId == user && c.Studio.Kind == TemplateKind.Studio && c.Studio.State != TemplateState.Archived)
            .Select(c => new ThreadInfo(c.Version, c.Turns.Count, c.Studio.PublishedVersion, c.Studio.State,
                c.Turns.Where(t => t.RequestId == request).Select(t => new Previous(t.Digest, t.TaskId,
                    t.LatestTaskId ?? t.TaskId, t.Stopped, t.Position)).SingleOrDefault(),
                c.Turns.Any(t => !t.Stopped && (t.LatestTaskId == null
                    ? t.Task.Status != State.Completed && t.Task.Status != State.Failed
                    : t.LatestTask!.Status != State.Completed && t.LatestTask.Status != State.Failed)),
                c.Turns.OrderByDescending(t => t.Position).Select(t =>
                    !t.Stopped && t.Task.ToolPolicyJson != null ? t.LatestTaskId ?? t.TaskId : (Guid?)null).FirstOrDefault()))
            .SingleOrDefault());

    private IQueryable<RequestTemplate> Studios(string user) => db.RequestTemplates.AsNoTracking()
        .Where(t => t.Kind == TemplateKind.Studio && t.UserId == user && t.State != TemplateState.Archived);

    private IQueryable<StudioConversation> Threads(string user, Guid id) => db.StudioConversations.AsNoTracking()
        .Where(c => c.TemplateId == id && !c.Archived && c.Studio.UserId == user &&
            c.Studio.Kind == TemplateKind.Studio && c.Studio.State != TemplateState.Archived);

    private static string Title(string? text) => text?.Trim() is { Length: > 0 and <= 128 } value &&
        !value.Any(char.IsControl) ? value : throw new AdmissionException(422, "Choose a title of 1–128 characters.");

    internal async Task<object> ListAsync(string user, CancellationToken ct)
    {
        var rows = await Studios(user).Select(t => new
        {
            t.Id, t.Name, t.State, t.Revision, t.PublishedVersion,
            Json = t.Versions.Single(v => v.Version == t.PublishedVersion).DefinitionJson,
            Count = db.StudioConversations.Count(c => c.TemplateId == t.Id && !c.Archived),
            UpdatedAtUtc = db.StudioConversations.Where(c => c.TemplateId == t.Id && !c.Archived)
                .Max(c => (DateTime?)c.UpdatedAtUtc) ?? t.UpdatedAtUtc
        }).ToListAsync(ct);
        return rows.OrderByDescending(t => t.UpdatedAtUtc).Select(t =>
        {
            var model = TemplateStore.ReadDefinition(t.Json, t.PublishedVersion!.Value, false);
            return new { t.Id, t.Name, t.State, t.Revision, t.Count, t.UpdatedAtUtc, model.Model, model.Source, model.Pipeline };
        }).ToArray();
    }

    private sealed record VersionRow(string Name, TemplateState State, int Revision, int? PublishedVersion,
        int Version, string DefinitionJson, DateTime UpdatedAtUtc);
    private sealed record ThreadRow(Guid Id, int Version, string Title, DateTime UpdatedAtUtc, bool Busy);

    private static readonly Func<AppDbContext, string, Guid, int?, CancellationToken, Task<VersionRow?>> DefinitionByVersion =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, int? version, CancellationToken ct) =>
            (from t in d.RequestTemplates
             where t.Id == id && t.UserId == user && t.Kind == TemplateKind.Studio && t.State != TemplateState.Archived
             from v in t.Versions where v.Version == (version ?? t.PublishedVersion)
             select new VersionRow(t.Name, t.State, t.Revision, t.PublishedVersion, v.Version, v.DefinitionJson, t.UpdatedAtUtc))
             .SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, Guid, CancellationToken, Task<int?>> ThreadVersion =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id, Guid thread, CancellationToken ct) =>
            d.StudioConversations.Where(c => c.Id == thread && c.TemplateId == id && !c.Archived && c.Studio.UserId == user &&
                c.Studio.Kind == TemplateKind.Studio && c.Studio.State != TemplateState.Archived)
                .Select(c => (int?)c.Version).SingleOrDefault());

    private static readonly Func<AppDbContext, string, Guid, IAsyncEnumerable<ThreadRow>> Conversations =
        EF.CompileAsyncQuery((AppDbContext d, string user, Guid id) =>
            d.StudioConversations.Where(c => c.TemplateId == id && !c.Archived && c.Studio.UserId == user &&
                c.Studio.Kind == TemplateKind.Studio && c.Studio.State != TemplateState.Archived)
            .OrderByDescending(c => c.UpdatedAtUtc)
            .Select(c => new ThreadRow(c.Id, c.Version, c.Title, c.UpdatedAtUtc,
                c.Turns.Any(t => !t.Stopped && (t.LatestTaskId == null
                    ? t.Task.Status != State.Completed && t.Task.Status != State.Failed
                    : t.LatestTask!.Status != State.Completed && t.LatestTask.Status != State.Failed)))));

    private async Task<TemplateDetailsDto> DefinitionAsync(string user, Guid id, int? version, CancellationToken ct)
    {
        var row = await DefinitionByVersion(db, user, id, version, ct) ?? throw new KeyNotFoundException();
        return new(new(id, row.Name, row.State, null, row.Revision, row.PublishedVersion, row.PublishedVersion!.Value,
            row.UpdatedAtUtc, 0, null), row.Version, TemplateStore.ReadDefinition(row.DefinitionJson, row.Version, false));
    }

    internal async Task<object> GetAsync(string user, Guid id, CancellationToken ct)
    {
        var details = await DefinitionAsync(user, id, null, ct);
        var conversations = await Conversations(db, user, id).ToArrayAsync(ct);
        return new { details.Template, details.Definition, details.Version, conversations };
    }

    internal async Task<object> ChangeAsync(string user, Guid id, StudioChange change, CancellationToken ct)
    {
        var name = change.Action == "rename" ? Title(change.Name) : null;
        TemplateState? state = change.Action switch
        {
            "pause" => TemplateState.Paused, "resume" => TemplateState.Published,
            "archive" => TemplateState.Archived, "rename" => null,
            _ => throw new AdmissionException(422, "Unknown studio action.")
        };
        var now = time.GetUtcNow().UtcDateTime;
        var count = await Studios(user).Where(t => t.Id == id && t.Revision == change.Revision)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.Name, t => name ?? t.Name)
                .SetProperty(t => t.State, t => state ?? t.State).SetProperty(t => t.UpdatedAtUtc, now)
                .SetProperty(t => t.Revision, t => t.Revision + 1), ct);
        if (count != 1) throw new AdmissionException(409, "Studio changed. Refresh and retry.");
        return new { id };
    }

    internal async Task<object> CreateAsync(string user, Guid id, ConversationChange request, CancellationToken ct)
    {
        var version = await Studios(user).Where(s => s.Id == id && s.State == TemplateState.Published)
            .Select(s => s.PublishedVersion).SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException();
        var thread = new StudioConversation { TemplateId = id, Title = Title(request.Title), Version = version,
            UpdatedAtUtc = time.GetUtcNow().UtcDateTime };
        db.StudioConversations.Add(thread);
        await db.SaveChangesAsync(ct);
        return new { thread.Id };
    }

    internal async Task<object> UpdateAsync(string user, Guid id, Guid conversation, ConversationChange request, CancellationToken ct)
    {
        var title = request.Archive ? null : Title(request.Title);
        if (await Threads(user, id).Where(c => c.Id == conversation)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.Archived, request.Archive)
                    .SetProperty(c => c.Title, c => title ?? c.Title), ct) != 1) throw new KeyNotFoundException();
        return new { id = conversation };
    }

    internal async Task<RunResultsDto> ReadAsync(string user, Guid id, Guid conversation, Guid task, CancellationToken ct)
    {
        var active = await TaskAccess(db, user, id, conversation, task, ct) ?? throw new KeyNotFoundException();
        var result = await results.ReadAsync(user, task, 0, ct);
        if (result.ToolCalls == null) return result;
        if (!active) return result with { ToolCalls = null };
        return language.Value.EnableTools ? result : result with { ToolCalls = null, ToolError = "Tool calling is disabled on this service." };
    }

    internal async Task<CancelledRunDto> StopAsync(string user, Guid id, Guid conversation, Guid task, CancellationToken ct)
    {
        _ = await TaskAccess(db, user, id, conversation, task, ct) ?? throw new KeyNotFoundException();
        var result = await results.ReadAsync(user, task, 0, ct);
        if (result.ToolCalls == null && result.Terminal)
            return await results.CancelAsync(user, task, ct);
        var changed = await db.StudioTurns.Where(t => t.ConversationId == conversation &&
                t.Conversation.Studio.UserId == user && (t.LatestTaskId ?? t.TaskId) == task &&
                t.Task.ToolPolicyJson != null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Stopped, true), ct);
        if (result.ToolCalls != null)
        {
            if (changed != 1) throw new AdmissionException(409, "Stop the latest step in this conversation.");
            return new(task, "Stopped", true);
        }
        return await results.CancelAsync(user, task, ct);
    }

    internal async Task<object> HistoryAsync(string user, Guid id, Guid conversation, CancellationToken ct)
    {
        var version = await ThreadVersion(db, user, id, conversation, ct) ?? throw new KeyNotFoundException();
        var details = await DefinitionAsync(user, id, version, ct);
        var turns = await Turns(db, user, id, conversation).ToArrayAsync(ct);
        return new { details.Version, details.Definition, turns = turns.Select(t => new
        {
            t.RequestId, t.TaskId, t.RootTaskId, t.Status, t.CreatedAt, t.ContextTrimmed, t.Stopped, t.StepCount, t.TotalUsd,
            inputs = JsonSerializer.Deserialize<JsonElement>(t.InputsJson),
            files = t.Artifacts.Select(reference =>
            {
                if (!ArtifactReference.TryParse(reference, out var file) || file.TaskId != id ||
                    file.FileType != TaskUploadFileType.Input)
                    throw new InvalidDataException("Invalid attachment reference.");
                return new { name = file.InputName, format = file.FileExtension, url = storage.Read(file, user, null).AbsoluteUri };
            }).ToArray()
        }).ToArray() };
    }

    internal async Task<object> SubmitAsync(string user, Guid id, Guid conversation, StudioRequest request, bool quote, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.Inputs == null) throw new AdmissionException(422, "Missing request or inputs.");
        var thread = await Current(db, user, id, conversation, request.RequestId, ct) ?? throw new KeyNotFoundException();
        var digest = request.EnabledTools == null ? RequestIdentity.Hash(request.Inputs) :
            RequestIdentity.Hash(new { request.Inputs, request.EnabledTools });
        var continuation = request.ToolResponse;
        if (thread.Previous != null)
        {
            if (thread.Previous.Digest != digest) throw new AdmissionException(409, "Request already used.");
            if (continuation == null) return new { thread.Previous.TaskId };
            if (thread.Previous.Stopped || request.Position != thread.Previous.Position)
                throw new AdmissionException(409, "This exchange has stopped or changed.");
        }
        else if (continuation != null) throw new AdmissionException(409, "Missing initial turn.");
        if (thread.Version != thread.PublishedVersion || thread.State != TemplateState.Published ||
            request.Position != thread.Count - (continuation == null ? 0 : 1))
            throw new AdmissionException(409, "Studio or conversation changed. Refresh and retry.");
        if (!quote && string.IsNullOrEmpty(request.QuoteId)) throw new AdmissionException(409, "Refresh the quote.");
        var definition = (await DefinitionAsync(user, id, thread.Version, ct)).Definition;
        var turn = scope.StudioTurn = new StudioTurn { ConversationId = conversation, RequestId = request.RequestId,
            InputsJson = JsonSerializer.Serialize(request.Inputs), Digest = digest, Position = request.Position };
        if (continuation == null && (definition.Source == "language" || definition.Pipeline == "text-generation" || definition.ToolPolicy != null))
        {
            if (thread.Pending) throw new AdmissionException(409, "Wait for the current response.");
            if (language.Value.EnableTools && thread.LastToolTask is Guid last && (await results.ReadAsync(user, last, 0, ct)).ToolCalls != null)
                throw new AdmissionException(409, "Complete or stop the pending tool request.");
            if (request.Inputs.TryGetValue("prompt", out var prompt) && prompt.ValueKind == JsonValueKind.String)
            {
                var context = await ContextAsync(user, definition, turn, prompt, ct);
                if (definition.ToolPolicy == null || request.EnabledTools is not { Length: > 0 }) request.Inputs["prompt"] = context;
            }
        }
        var run = new ModelRun(request.Inputs, Version: thread.Version, QuoteId: request.QuoteId)
            { EnabledTools = definition.ToolPolicy != null ? request.EnabledTools ?? [] : request.EnabledTools, ToolResponse = continuation };
        var key = $"{conversation:N}-{request.RequestId:N}";
        if (continuation != null)
        {
            key += $"-{continuation.TaskId:N}";
            if (thread.Previous!.TaskId != continuation.TaskId)
            {
                var existing = await runs.ReplayStudioStepAsync(user, id, key, run, ct);
                if (existing == null) throw new AdmissionException(409, "Refresh the conversation.");
                return new { existing.TaskId };
            }
        }
        if (quote) return await runs.QuoteTemplateAsync(user, id, run, ct);
        var started = await runs.RunTemplateAsync(user, id, key, run, ct);
        return new { started.TaskId };
    }

    private async Task<JsonElement> ContextAsync(string user, TemplateDefinition definition, StudioTurn turn, JsonElement prompt, CancellationToken ct)
    {
        var previous = await Recent(db, user, turn.ConversationId).ToArrayAsync(ct);
        var model = CompletionModel.All.FirstOrDefault(m => m.Id == definition.Model && m.Revision == definition.Revision && m.Format != ChatFormat.None);
        var messages = new List<ChatTurn> { new("user", prompt) };
        string Render()
        {
            if (model == null) return messages.Count == 1 ? prompt.GetString()! :
                string.Join("\n", messages.Select(m => $"{m.Role}: {m.Content.GetString()}")) + "\nassistant:";
            try { return model.Render(messages.ToArray()); }
            catch (CompletionError error) { throw new AdmissionException(422, error.Message); }
        }
        var text = Render();
        var limit = Math.Min(definition.Inputs.First(i => i.Name == "prompt").MaxBytes ?? 32768,
            definition.ContextTokens > 0 ? Math.Max(0, definition.ContextTokens - definition.MaxNewTokens) : 32768);
        turn.ContextTrimmed = previous.Length > 16;
        foreach (var row in previous.Take(16))
        {
            var answer = RunResults.ContextText(row.Output, row.Cooperative);
            if (string.IsNullOrWhiteSpace(answer) || row.Policy != null && answer.Contains("<tool_call>", StringComparison.Ordinal)) continue;
            // A previous media-only turn has no text to replay and its file belongs to that turn.
            if (!JsonSerializer.Deserialize<JsonElement>(row.Inputs).TryGetProperty("prompt", out var question) ||
                question.ValueKind != JsonValueKind.String) continue;
            messages.InsertRange(0, new ChatTurn[] { new("user", question),
                new("assistant", JsonSerializer.SerializeToElement(answer)) });
            var candidate = Render();
            if (Encoding.UTF8.GetByteCount(candidate) > limit) { messages.RemoveRange(0, 2); turn.ContextTrimmed = true; break; }
            text = candidate;
        }
        if (definition.ToolPolicy != null) scope.StudioMessages = messages.ToArray();
        return JsonSerializer.SerializeToElement(text);
    }
}
