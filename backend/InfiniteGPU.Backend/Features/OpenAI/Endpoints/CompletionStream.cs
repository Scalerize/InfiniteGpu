using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.Http.Features;

namespace InfiniteGPU.Backend.Features.OpenAI.Endpoints;

/// <summary>Convert stable prefixes from the native leader to append-only SSE deltas.</summary>
internal sealed class CompletionStream(HttpContext context, CompletionTicket ticket, bool includeUsage,
    ToolPolicy? tools = null)
{
    // Without stream_options.include_usage the key must be absent. With it, each ordinary
    // chunk contains usage:null and a final empty choices array carries the token counts.
    private static readonly JsonSerializerOptions WithoutUsage = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private string _visible = "";
    private Guid _attempt;

    internal async Task StartAsync(CancellationToken ct)
    {
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await KeepAliveAsync(ct);
        if (ticket.Chat) await ChunkAsync([CompletionChoiceDto.Chunk(0, new("assistant", ""), null)], null, ct);
    }

    internal Task KeepAliveAsync(CancellationToken ct) => WriteAsync(context.Response, ": keep-alive\n\n", ct);

    // The leader may report its entire response before the durable receipt. Hold back the
    // final Unicode scalar until the next stable update or the completion transaction.
    private static int VisibleEnd(string text) => text.Length == 0 ? 0 :
        text.Length - (char.IsLowSurrogate(text[^1]) ? 2 : 1);

    // The pinned grammar decides between calls and text at the first non-space character.
    // A forced choice cannot publish even ordinary text until output validation succeeds.
    private bool Hold(string prefix)
    {
        if (tools == null || _visible.Length > 0) return false;
        var candidate = prefix.AsSpan().TrimStart();
        return tools.Choice is not ("auto" or "none") || candidate.IsEmpty || candidate[0] == '<';
    }

    internal bool HasNewText(CompletionFeed.Snapshot snapshot) =>
        !snapshot.Terminal && !snapshot.Interrupted && !Hold(snapshot.Prefix) && VisibleEnd(snapshot.Prefix) > _visible.Length;

    internal async Task PrefixAsync(CompletionFeed.Subscription subscription, CompletionFeed.Snapshot snapshot,
        CancellationToken ct)
    {
        if (snapshot.Interrupted || _visible.Length != 0 && _attempt != snapshot.Attempt)
            throw CompletionError.Interrupted();
        if (!snapshot.Prefix.StartsWith(_visible, StringComparison.Ordinal))
            throw CompletionError.Interrupted();
        if (Hold(snapshot.Prefix)) return;
        var end = VisibleEnd(snapshot.Prefix);
        if (end <= _visible.Length) return;
        ct.ThrowIfCancellationRequested();
        if (!subscription.BeginWrite(snapshot.Attempt)) return;
        var written = false;
        try
        {
            await ChoiceAsync(0, snapshot.Prefix[_visible.Length..end], null, ct);
            written = true;
            _attempt = snapshot.Attempt;
            _visible = snapshot.Prefix[..end];
        }
        finally { subscription.EndWrite(written); }
    }

    internal async Task FinishAsync(CompletionResult result, CancellationToken ct)
    {
        if (result.Calls is { } calls)
        {
            if (_visible.Length != 0) throw CompletionError.Interrupted();
            var deltas = new ToolDeltaDto[calls.Length];
            for (int j = 0; j < calls.Length; ++j)
                deltas[j] = new(j, calls[j].Id, calls[j].Type, calls[j].Function);
            await ChunkAsync([CompletionChoiceDto.Chunk(0, new(null, null, deltas), null)], null, ct);
            await ChoiceAsync(0, "", "tool_calls", ct);
        }
        else for (int i = 0; i < result.Text.Length; i++)
        {
            var sent = i == 0 ? _visible : "";
            string value = result.Text[i];
            if (!value.StartsWith(sent, StringComparison.Ordinal)) throw CompletionError.Interrupted();
            if (value.Length > sent.Length) await ChoiceAsync(i, value[sent.Length..], null, ct);
            await ChoiceAsync(i, "", result.Tokens.FinishReasons[i], ct);
        }
        if (includeUsage) await ChunkAsync([], CompletionUsageDto.From(result), ct);
        await WriteAsync(context.Response, "data: [DONE]\n\n", ct);
    }

    private Task ChoiceAsync(int index, string text, string? reason, CancellationToken ct)
    {
        var choice = ticket.Chat
            ? CompletionChoiceDto.Chunk(index, new(null, reason == null ? text : null), reason)
            : CompletionChoiceDto.Plain(index, text, reason);
        return ChunkAsync([choice], null, ct);
    }

    private Task ChunkAsync(CompletionChoiceDto[] choices, CompletionUsageDto? usage, CancellationToken ct)
    {
        var type = ticket.Chat ? "chat.completion.chunk" : "text_completion";
        var chunk = new CompletionResponseDto(ticket.Id, type, ticket.Created, ticket.Model, choices, usage);
        var json = JsonSerializer.Serialize(chunk, includeUsage ? JsonSerializerOptions.Web : WithoutUsage);
        return WriteAsync(context.Response, "data: " + json + "\n\n", ct);
    }

    internal static Task ErrorAsync(HttpResponse response, CompletionError error, CancellationToken ct) =>
        WriteAsync(response, "data: " + JsonSerializer.Serialize(error.Body) + "\n\ndata: [DONE]\n\n", ct);

    private static async Task WriteAsync(HttpResponse response, string text, CancellationToken ct)
    {
        await response.WriteAsync(text, ct);
        await response.Body.FlushAsync(ct);
    }
}
