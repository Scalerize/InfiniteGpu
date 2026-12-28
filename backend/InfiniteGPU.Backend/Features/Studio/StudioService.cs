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
internal sealed record StudioRequest(Guid RequestId, int Position, Dictionary<string, JsonElement> Inputs, string? QuoteId);

internal sealed class StudioService(AppDbContext db, TimeProvider time, RunContext scope, ModelRuns runs,
    RunResults results, TaskArtifactStorage storage)
{
    private sealed record TurnRow(Guid RequestId, string InputsJson, List<string> Artifacts, bool ContextTrimmed,
        Guid TaskId, State Status, DateTime CreatedAt);

    // History signs new links. Verify both owners again at the point where references are read.
    private static readonly Func<AppDbContext, string, Guid, Guid, IAsyncEnumerable<TurnRow>> Turns =
        EF.CompileAsyncQuery((AppDbContext context, string owner, Guid studio, Guid conversation) =>
            context.StudioTurns.TagWith("Studio.History").Where(t => t.ConversationId == conversation &&
                    t.Conversation.TemplateId == studio && !t.Conversation.Archived &&
                    t.Conversation.Studio.UserId == owner && t.Conversation.Studio.Kind == TemplateKind.Studio &&
                    t.Conversation.Studio.State != TemplateState.Archived && t.Task.UserId == owner && t.Task.User.IsActive)
                .OrderBy(t => t.Position).Select(t => new TurnRow(t.RequestId, t.InputsJson, t.Artifacts,
                    t.ContextTrimmed, t.TaskId, t.Task.Status, t.Task.CreatedAt)));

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

    private async Task<TemplateDetailsDto> DefinitionAsync(string user, Guid id, int? version, CancellationToken ct)
    {
        var row = await (from t in Studios(user) where t.Id == id
                         from v in t.Versions where v.Version == (version ?? t.PublishedVersion)
                         select new { t.Name, t.State, t.Revision, t.PublishedVersion, v.Version, v.DefinitionJson, t.UpdatedAtUtc })
            .SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException();
        return new(new(id, row.Name, row.State, null, row.Revision, row.PublishedVersion, row.PublishedVersion!.Value,
            row.UpdatedAtUtc, 0, null), row.Version, TemplateStore.ReadDefinition(row.DefinitionJson, row.Version, false));
    }

    internal async Task<object> GetAsync(string user, Guid id, CancellationToken ct)
    {
        var details = await DefinitionAsync(user, id, null, ct);
        var conversations = await Threads(user, id).OrderByDescending(c => c.UpdatedAtUtc)
            .Select(c => new { c.Id, c.Version, c.Title, c.UpdatedAtUtc,
                Busy = c.Turns.Any(t => t.Task.Status != State.Completed && t.Task.Status != State.Failed) }).ToArrayAsync(ct);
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

    internal async Task CheckAsync(string user, Guid id, Guid conversation, Guid task, CancellationToken ct)
    {
        if (!await Threads(user, id).AnyAsync(c => c.Id == conversation && c.Turns.Any(t => t.TaskId == task), ct))
            throw new KeyNotFoundException();
    }

    internal async Task<object> HistoryAsync(string user, Guid id, Guid conversation, CancellationToken ct)
    {
        var thread = await Threads(user, id).SingleOrDefaultAsync(c => c.Id == conversation, ct) ?? throw new KeyNotFoundException();
        var details = await DefinitionAsync(user, id, thread.Version, ct);
        var turns = await Turns(db, user, id, conversation).ToArrayAsync(ct);
        return new { details.Version, details.Definition, turns = turns.Select(t => new
        {
            t.RequestId, t.TaskId, t.Status, t.CreatedAt, t.ContextTrimmed,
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
        var thread = await Threads(user, id).Where(c => c.Id == conversation)
            .Select(c => new { c.Version, Count = c.Turns.Count, c.Studio.PublishedVersion, c.Studio.State,
                Previous = c.Turns.Where(t => t.RequestId == request.RequestId).Select(t => new { t.Digest, t.TaskId }).SingleOrDefault(),
                Pending = c.Turns.Any(t => t.Task.Status != State.Completed && t.Task.Status != State.Failed) })
            .SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException();
        var digest = RequestIdentity.Hash(request.Inputs);
        if (thread.Previous != null)
        {
            if (thread.Previous.Digest != digest) throw new AdmissionException(409, "Request already used.");
            return new { thread.Previous.TaskId };
        }
        if (thread.Version != thread.PublishedVersion || thread.State != TemplateState.Published || request.Position != thread.Count)
            throw new AdmissionException(409, "Studio or conversation changed. Refresh and retry.");
        if (!quote && string.IsNullOrEmpty(request.QuoteId)) throw new AdmissionException(409, "Refresh the quote.");
        var definition = (await DefinitionAsync(user, id, thread.Version, ct)).Definition;
        var turn = scope.StudioTurn = new StudioTurn { ConversationId = conversation, RequestId = request.RequestId,
            InputsJson = JsonSerializer.Serialize(request.Inputs), Digest = digest, Position = thread.Count };
        if ((definition.Source == "language" || definition.Pipeline == "text-generation") &&
            request.Inputs.TryGetValue("prompt", out var prompt) && prompt.ValueKind == JsonValueKind.String)
        {
            if (thread.Pending) throw new AdmissionException(409, "Wait for the current response.");
            request.Inputs["prompt"] = await ContextAsync(user, definition, turn, prompt, ct);
        }
        var run = new ModelRun(request.Inputs, Version: thread.Version, QuoteId: request.QuoteId);
        if (quote) return await runs.QuoteTemplateAsync(user, id, run, ct);
        var key = $"{conversation:N}-{request.RequestId:N}";
        var started = await runs.RunTemplateAsync(user, id, key, run, ct);
        return new { started.TaskId };
    }

    private async Task<JsonElement> ContextAsync(string user, TemplateDefinition definition, StudioTurn turn, JsonElement prompt, CancellationToken ct)
    {
        var previous = await db.StudioTurns.AsNoTracking().Where(t => t.ConversationId == turn.ConversationId &&
            t.Task.Status == State.Completed).OrderByDescending(t => t.Position).Take(17)
            .Select(t => new { t.TaskId, t.InputsJson }).ToArrayAsync(ct);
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
            var response = await results.ReadAsync(user, row.TaskId, 0, ct);
            var answer = response.Items.SelectMany(i => i.Outputs.Values).FirstOrDefault(v => v.ValueKind == JsonValueKind.String);
            if (answer.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(answer.GetString())) continue;
            messages.InsertRange(0, new ChatTurn[] { new("user", JsonSerializer.Deserialize<JsonElement>(row.InputsJson).GetProperty("prompt")), new("assistant", answer) });
            var candidate = Render();
            if (Encoding.UTF8.GetByteCount(candidate) > limit) { turn.ContextTrimmed = true; break; }
            text = candidate;
        }
        return JsonSerializer.SerializeToElement(text);
    }
}
