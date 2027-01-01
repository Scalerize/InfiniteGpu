using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Client;

public sealed partial class InferenceClient
{
    private sealed record Choice(Message Message, [property: JsonPropertyName("finish_reason")] string Reason);
    private sealed record Answer(Choice[]? Choices, string? Id);
    private sealed record Chat(string Model, IReadOnlyList<Message> Messages, IReadOnlyList<ToolDefinition> Tools,
        [property: JsonPropertyName("max_cost_usd")] decimal? Maximum);
    private sealed record Signature(int Version, bool AllowTools = false);
    private sealed record Quote(string QuoteId);
    private sealed record Ticket(Guid TaskId);
    private sealed record Item(Dictionary<string, JsonElement> Outputs);
    private sealed record RunResult(Guid TaskId, bool Terminal, string Status, ToolCall[]? ToolCalls, string? ToolError, Item[] Items);
    private sealed record Reply<T>(T Data, HttpStatusCode Status, TimeSpan RetryAfter);

    private async Task<Reply<T>> SendAsync<T>(string route, HttpContent? body, CancellationToken ct, string? replayKey = null)
    {
        ct.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, route) { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        if (replayKey != null) request.Headers.Add("Idempotency-Key", replayKey);
        if (route == "chat/completions" && body != null) request.Headers.Add("Prefer", "respond-async");
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<T>(Wire, ct) ?? throw new InvalidDataException("Missing response.");
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(3);
        if (delay > TimeSpan.FromHours(24)) throw new InvalidDataException("Retry later.");
        return new(data, response.StatusCode, delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(100));
    }

    private async Task<Dictionary<string, ToolKit.Entry>> SelectAsync(Checkpoint state, CancellationToken ct)
    {
        var entries = _kit.Snapshot();
        if (state.TemplateId != null)
        {
            var signature = (await SendAsync<Signature>($"templates/{state.TemplateId:D}", null, ct)).Data;
            if (signature.Version < 1 || state.TemplateVersion != null && state.TemplateVersion != signature.Version)
                throw new InvalidDataException("Template version changed.");
            state.TemplateVersion = signature.Version;
            state.AllowTools = signature.AllowTools;
            if (!state.AllowTools) entries = [];
        }
        foreach (var entry in entries)
            if (ToolKit.Sensitive(JsonSerializer.Serialize(entry.Definition, Wire), _key))
                throw new InvalidDataException("Remove credentials from tool definitions.");
        var fingerprint = ToolKit.Fingerprint(entries, state.AllowTools);
        if (state.Catalog != null && !string.Equals(state.Catalog, fingerprint, StringComparison.Ordinal))
            throw new InvalidDataException("Tool selection or origin changed. Review it before starting a new exchange.");
        state.Catalog = fingerprint;
        return entries.ToDictionary(t => t.Definition.Function.Name, StringComparer.Ordinal);
    }

    private async Task<InferenceReply> ChatStepAsync(Checkpoint state, Dictionary<string, ToolKit.Entry> tools,
        ExchangeJournal.Lease? lease, CancellationToken ct)
    {
        const string path = "chat/completions";
        Reply<Answer> response;
        if (state.ChatId == null)
        {
            state.Replay ??= Guid.NewGuid().ToString("N");
            await SaveAsync(state, lease);
            var chat = new Chat(state.Model!, state.Messages, tools.Values.Select(t => t.Definition).ToArray(), state.Maximum);
            response = await SendAsync<Answer>(path, JsonContent.Create(chat, options: Wire), ct, state.Replay);
        }
        else response = await SendAsync<Answer>(path + "/" + state.ChatId, null, ct);

        while (response.Status == HttpStatusCode.Accepted)
        {
            var id = response.Data.Id;
            if (id is not { Length: 41 } || !id.StartsWith("chatcmpl-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(id.AsSpan(9), "N", out _) || state.ChatId != null && id != state.ChatId)
                throw new InvalidDataException("Invalid completion identity.");
            if (state.ChatId == null)
            {
                state.ChatId = id;
                await SaveAsync(state, lease);
                Publish(state, ExchangeStage.Waiting);
            }
            await Task.Delay(response.RetryAfter, ct);
            response = await SendAsync<Answer>(path + "/" + id, null, ct);
        }
        if (state.ChatId != null && state.ChatId != response.Data.Id ||
            response.Data.Choices is not [{ Message: { Role: "assistant" } message } choice] ||
            (choice.Reason == "tool_calls" ? message.Calls is not { Length: > 0 } :
                message.Calls != null || message.Content == null || choice.Reason is not ("stop" or "length")))
            throw new InvalidDataException("Incomplete or unexpected model response.");
        return new(message.Content, message.Calls, choice.Reason, response.Data.Id);
    }

    private async Task<InferenceReply> TemplateStepAsync(Checkpoint state, Dictionary<string, ToolKit.Entry> tools,
        ExchangeJournal.Lease? lease, CancellationToken ct)
    {
        if (state.RunId == null)
        {
            var route = $"templates/{state.TemplateId:D}";
            var inputs = new Dictionary<string, JsonElement> { ["prompt"] = JsonSerializer.SerializeToElement(state.Messages[0].Content) };
            if (state.AdditionalInputs != null)
                foreach (var (name, value) in state.AdditionalInputs) inputs.Add(name, value);
            var run = new ModelRun(inputs,
                Version: state.TemplateVersion, MaxCostUsd: state.Maximum)
            {
                Tools = state.AllowTools && tools.Count > 0 ? tools.Values.Select(t => t.Definition).ToArray() : null,
                ToolResponse = state.Previous
            };
            if (state.Quote == null)
            {
                Publish(state, ExchangeStage.Quoting);
                var quote = (await SendAsync<Quote>(route + "/quotes", JsonContent.Create(run, options: Wire), ct)).Data;
                if (string.IsNullOrEmpty(quote.QuoteId)) throw new InvalidDataException("Missing quote.");
                state.Quote = quote.QuoteId;
            }
            state.Replay ??= Guid.NewGuid().ToString("N");
            await SaveAsync(state, lease);
            Reply<Ticket> accepted;
            try
            {
                accepted = await SendAsync<Ticket>(route + "/runs",
                    JsonContent.Create(run with { QuoteId = state.Quote }, options: Wire), ct, state.Replay);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
            {
                // A manual resume may request a fresh quote for the same inputs and replay identity.
                state.Quote = null;
                await SaveAsync(state, lease);
                throw;
            }
            if (accepted.Data.TaskId == Guid.Empty) throw new InvalidDataException("Missing task identifier.");
            state.RunId = accepted.Data.TaskId;
            await SaveAsync(state, lease);
            Publish(state, ExchangeStage.Waiting);
        }

        string path = $"runs/{state.RunId:D}";
        while (true)
        {
            var response = await SendAsync<RunResult>(path, null, ct);
            var result = response.Data;
            if (result.TaskId != state.RunId) throw new InvalidDataException("Unexpected task identity.");
            if (!result.Terminal)
            {
                await Task.Delay(response.RetryAfter, ct);
                continue;
            }
            if (result.Status != "Completed" || result.ToolError != null)
                throw new InvalidDataException("Inference failed or returned an unverified tool call.");
            if (result.ToolCalls is { Length: > 0 } calls)
                return new(null, calls, "tool_calls", state.RemoteId);
            if (result.Items is not [var item] || !item.Outputs.TryGetValue("text", out var text) ||
                text.ValueKind != JsonValueKind.String) throw new InvalidDataException("Expected a text result.");
            return new(text.GetString(), null, "stop", state.RemoteId);
        }
    }

    private async Task CancelAsync(Checkpoint state)
    {
        string? route = state.RunId != null ? $"runs/{state.RunId:D}/cancel" :
            state.ChatId != null ? $"chat/completions/{state.ChatId}/cancel" : null;
        if (route == null) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await SendAsync<JsonElement>(route, JsonContent.Create(new Dictionary<string, string>()), stop.Token); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException) { }
    }
}
