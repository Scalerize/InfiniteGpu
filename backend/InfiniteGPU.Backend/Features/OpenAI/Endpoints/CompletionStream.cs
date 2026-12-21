using System.Text.Json;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using Microsoft.AspNetCore.Http.Features;

namespace InfiniteGPU.Backend.Features.OpenAI.Endpoints;

/// <summary>Convert stable prefixes from the native leader to append-only SSE deltas.</summary>
internal sealed class CompletionStream(HttpContext context, CompletionTicket ticket, bool includeUsage)
{
    private string _visible = "";
    private Guid _attempt;

    internal async Task StartAsync(CancellationToken ct)
    {
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await KeepAliveAsync(ct);
        if (ticket.Chat) await ChoiceAsync(new { role = "assistant", content = "" }, 0, null, ct);
    }

    internal Task KeepAliveAsync(CancellationToken ct) => WriteAsync(context.Response, ": keep-alive\n\n", ct);

    // The leader may report its entire response before the durable receipt. Hold back the
    // final Unicode scalar until the next stable update or the completion transaction.
    private static int VisibleEnd(string text) => text.Length == 0 ? 0 :
        text.Length - (char.IsLowSurrogate(text[^1]) ? 2 : 1);

    internal bool HasNewText(CompletionFeed.Snapshot snapshot) =>
        !snapshot.Terminal && !snapshot.Interrupted && VisibleEnd(snapshot.Prefix) > _visible.Length;

    internal async Task PrefixAsync(CompletionFeed.Subscription subscription, CompletionFeed.Snapshot snapshot,
        CancellationToken ct)
    {
        if (snapshot.Interrupted || _visible.Length != 0 && _attempt != snapshot.Attempt)
            throw CompletionError.Interrupted();
        if (!snapshot.Prefix.StartsWith(_visible, StringComparison.Ordinal))
            throw CompletionError.Interrupted();
        var end = VisibleEnd(snapshot.Prefix);
        if (end <= _visible.Length) return;
        ct.ThrowIfCancellationRequested();
        if (!subscription.BeginWrite(snapshot.Attempt)) return;
        var written = false;
        try
        {
            await TextAsync(snapshot.Prefix[_visible.Length..end], 0, ct);
            written = true;
            _attempt = snapshot.Attempt;
            _visible = snapshot.Prefix[..end];
        }
        finally { subscription.EndWrite(written); }
    }

    internal async Task FinishAsync(CompletionResult result, CancellationToken ct)
    {
        for (int i = 0; i < result.Text.Length; i++)
        {
            var sent = i == 0 ? _visible : "";
            string value = result.Text[i];
            if (!value.StartsWith(sent, StringComparison.Ordinal)) throw CompletionError.Interrupted();
            if (value.Length > sent.Length) await TextAsync(value[sent.Length..], i, ct);
            await ChoiceAsync(ticket.Chat ? new { } : "", i, result.Tokens.FinishReasons[i], ct);
        }
        if (includeUsage) await ChunkAsync([], result.Usage, ct);
        await WriteAsync(context.Response, "data: [DONE]\n\n", ct);
    }

    private Task TextAsync(string text, int index, CancellationToken ct) =>
        ChoiceAsync(ticket.Chat ? new { content = text } : text, index, null, ct);

    private Task ChoiceAsync(object value, int index, string? reason, CancellationToken ct)
    {
        object choice = ticket.Chat
            ? new { index, delta = value, logprobs = (object?)null, finish_reason = reason }
            : new { index, text = value, logprobs = (object?)null, finish_reason = reason };
        return ChunkAsync([choice], null, ct);
    }

    private Task ChunkAsync(object[] choices, object? usage, CancellationToken ct)
    {
        var type = ticket.Chat ? "chat.completion.chunk" : "text_completion";
        object chunk = includeUsage
            ? new { id = ticket.Id, @object = type, created = ticket.Created, model = ticket.Model, choices, usage }
            : new { id = ticket.Id, @object = type, created = ticket.Created, model = ticket.Model, choices };
        return WriteAsync(context.Response, "data: " + JsonSerializer.Serialize(chunk) + "\n\n", ct);
    }

    internal static Task ErrorAsync(HttpResponse response, CompletionError error, CancellationToken ct) =>
        WriteAsync(response, "data: " + JsonSerializer.Serialize(error.Body) + "\n\ndata: [DONE]\n\n", ct);

    private static async Task WriteAsync(HttpResponse response, string text, CancellationToken ct)
    {
        await response.WriteAsync(text, ct);
        await response.Body.FlushAsync(ct);
    }
}
