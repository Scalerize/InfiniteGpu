using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.OpenAI.Endpoints;

internal sealed class CompletionHandler(CompletionFeed feed, CompletionStore store, ApiKeyAuthenticationService keys,
    IOptions<InferenceOptions> inference, IOptions<LanguageOptions> language, IOptions<JwtOptions> sessions, TimeProvider time)
{
    internal async Task<Results<Ok<CompletionResponseDto>, Accepted<PendingCompletionDto>>> GetAsync(
        HttpContext http, string id, bool chat)
    {
        var job = CompletionTicket.ParseId(id, chat);
        var saved = await store.ReadAsync(job, Access(http), chat, http.RequestAborted);
        Identify(http, saved.Ticket);
        return saved.Result == null ? Pending(http, saved.Ticket) : TypedResults.Ok(CompletionResponseDto.From(saved.Result));
    }

    internal async Task<Ok<CancelledCompletionDto>> CancelAsync(
        HttpContext http, string id, bool chat, TaskAssignmentService dispatcher)
    {
        var access = Access(http);
        var job = CompletionTicket.ParseId(id, chat);
        var ticket = await store.TicketAsync(job, access, chat, http.RequestAborted);
        Identify(http, ticket);
        if (ticket.Terminal || !await dispatcher.CancelTaskAsync(job, access.Owner, http.RequestAborted))
            throw new CompletionError(409, "already_finished", "Only a queued or running calculation can be cancelled.");
        return TypedResults.Ok(new CancelledCompletionDto(ticket.Id, "infinitegpu.job", "cancelled"));
    }

    internal async Task<Results<Ok<CompletionResponseDto>, Accepted<PendingCompletionDto>, EmptyHttpResult>> SubmitAsync(
        HttpContext http, bool chat)
    {
        var access = Access(http);
        var request = http.Request;
        if (!request.HasJsonContentType())
            throw new CompletionError(415, "invalid_content_type", "Send an application/json body.");
        if (request.ContentLength > inference.Value.MaxBodyMiB * 1048576L)
            throw new CompletionError(413, "request_too_large", "The request exceeds the configured body limit.");
        var headers = request.Headers;
        var (detached, wait) = Preference(headers);
        var key = headers["Idempotency-Key"];
        if (key.Count > 1) throw CompletionError.Invalid("Idempotency-Key", "Provide a single key.");
        CompletionInput input;
        try
        {
            var body = await request.ReadFromJsonAsync<CompletionBody>(CompletionBody.Json, http.RequestAborted)
                ?? throw CompletionError.Invalid(null, "A JSON request is required.");
            input = CompletionInput.Parse(body, access, key.Count == 0 ? null : key[0], chat, detached, language.Value);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Serializer messages can contain portions of a caller's prompt or unknown property names.
            throw CompletionError.Invalid(null, "Malformed JSON or unsupported parameter. Use text inputs and greedy decoding.");
        }

        input = await store.ResolveReplayAsync(input, http.RequestAborted);
        await using var subscription = feed.Listen(input);
        var ticket = await subscription.Admission.WaitAsync(http.RequestAborted);
        Identify(http, ticket);
        if (!ticket.Terminal && input.Detached)
        {
            subscription.Retain();
            http.Response.Headers["Preference-Applied"] = "respond-async";
            return Pending(http, ticket);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        var ct = deadline.Token;
        var stream = input.Stream ? new CompletionStream(http, ticket, input.IncludeUsage, input.Policy) : null;
        if (!ticket.Terminal)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(wait ?? inference.Value.MaxWaitSeconds));
            if (stream != null) await stream.StartAsync(ct);
            bool computing = false;
            var recheckAt = DateTimeOffset.MinValue;
            while (true)
            {
                var snapshot = subscription.Current();
                if (stream != null)
                {
                    if (!computing && !wait.HasValue &&
                        (snapshot.Attempt != Guid.Empty || ticket.Status == TaskState.InProgress))
                    {
                        // SSE comments keep the connection live while a large uncached model downloads.
                        // A request waiting for its first reservation still has a bounded queue timeout.
                        computing = true;
                        var limits = language.Value;
                        deadline.CancelAfter(TimeSpan.FromSeconds(limits.ConnectSeconds + limits.StartupSeconds +
                            limits.WorkSeconds + limits.AdditionalTransferSeconds));
                    }
                    if (stream.HasNewText(snapshot) && time.GetUtcNow() >= recheckAt)
                    {
                        // A cold model may have taken hours to load since the initial API key check.
                        // Only new progress can trigger a recheck. Keep-alives do not poll SQL.
                        await ReauthorizeAsync(http, access, ct);
                        recheckAt = time.GetUtcNow().AddSeconds(sessions.Value.SessionCacheSeconds);
                    }
                    await stream.PrefixAsync(subscription, snapshot, ct);
                }
                if (snapshot.Terminal) break;
                if (stream == null) await snapshot.Changed.WaitAsync(ct);
                else
                {
                    try { await snapshot.Changed.WaitAsync(TimeSpan.FromSeconds(15), ct); }
                    catch (TimeoutException) { await stream.KeepAliveAsync(ct); }
                }
            }
        }

        // Recheck long-lived requests before releasing the stored answer. No API key, user token
        // or EF context is captured by the shared generation feed.
        if (!ticket.Terminal) await ReauthorizeAsync(http, access, ct);
        var result = await subscription.ResultAsync().WaitAsync(ct);
        subscription.Retain();
        if (stream == null) return TypedResults.Ok(CompletionResponseDto.From(result));
        if (ticket.Terminal) await stream.StartAsync(ct);
        await stream.FinishAsync(result, ct);
        return TypedResults.Empty;
    }

    private (bool Detached, int? Wait) Preference(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue("Prefer", out var value)) return (false, null);
        var preference = value.ToString().Trim();
        if (preference.Equals("respond-async", StringComparison.OrdinalIgnoreCase)) return (true, null);
        if (preference.StartsWith("wait=", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(preference.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0 && seconds <= inference.Value.MaxWaitSeconds) return (false, seconds);
        throw CompletionError.Invalid("Prefer", $"Use respond-async or wait=1 to wait={inference.Value.MaxWaitSeconds}.");
    }

    private static void Identify(HttpContext http, CompletionTicket ticket)
    {
        http.Response.Headers.Location = ticket.Location;
        http.Response.Headers["X-Request-Id"] = ticket.Id;
        http.Response.Headers["X-InfiniteGPU-Task-Id"] = ticket.Job.ToString("D");
    }

    private static Accepted<PendingCompletionDto> Pending(HttpContext http, CompletionTicket ticket)
    {
        http.Response.Headers.RetryAfter = "3";
        return TypedResults.Accepted(ticket.Location, PendingCompletionDto.From(ticket));
    }

    private CompletionAccess Access(HttpContext http) =>
        new(http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw CompletionError.Unauthorized(),
            keys.Scope.KeyId ?? throw CompletionError.Unauthorized());

    private async Task ReauthorizeAsync(HttpContext http, CompletionAccess expected, CancellationToken ct)
    {
        if (await CompletionAuthentication.ResolveAsync(http, keys, ct) != expected.Owner || keys.Scope.KeyId != expected.KeyId)
            throw CompletionError.Unauthorized();
        if (keys.Scope.TemplatesOnly) throw CompletionError.Restricted();
    }
}
