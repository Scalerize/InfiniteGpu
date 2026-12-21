using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Handlers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Stripe;

namespace InfiniteGPU.Backend.Features.Finance.Endpoints;

public static class StripeWebhookEndpoints
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void MapStripeWebhookEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<FinanceOptions>>().Value;
        endpoints.MapPost("/api/webhooks/stripe", HandleStripeWebhook)
            .RequireRateLimiting(FinanceAdmission.Webhooks)
            .WithMetadata(new RequestSizeLimitAttribute(options.WebhookMaxBytes))
            .WithName("StripeWebhook").AllowAnonymous();
    }

    private static async Task<IResult> HandleStripeWebhook(HttpRequest request, IOptions<StripeKeys> configured,
        IOptions<FinanceOptions> limits, StripeNotificationHandler handler, ILogger<StripeNotificationHandler> logger,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        logger.LogInformation(new EventId(7222, "WebhookStarted"), "Checking Stripe notification");
        var status = 500;
        try
        {
            status = await ProcessAsync(request, configured.Value, limits.Value.WebhookMaxBytes, handler, ct);
            return Results.StatusCode(status);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            status = 400;
            return Results.BadRequest();
        }
        catch (BadHttpRequestException ex)
        {
            status = ex.StatusCode;
            return Results.StatusCode(status);
        }
        catch (OperationCanceledException) when (request.HttpContext.RequestAborted.IsCancellationRequested)
        {
            status = 499;
            throw;
        }
        finally
        {
            logger.LogInformation(new EventId(7223, "WebhookFinished"),
                "Stripe notification ended with HTTP {StatusCode} in {ElapsedMs} ms", status, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static async Task<int> ProcessAsync(HttpRequest request, StripeKeys keys, int limit,
        StripeNotificationHandler handler, CancellationToken ct)
    {
        if (!keys.Configured) return 503;
        if (request.ContentLength > limit) return 413;
        var signature = request.Headers["Stripe-Signature"].ToString();
        if (string.IsNullOrWhiteSpace(signature) || signature.Length > 4096) return 401;

        var bytes = ArrayPool<byte>.Shared.Rent(limit + 1);
        string body;
        try
        {
            var used = 0;
            while (used <= limit)
            {
                var count = await request.Body.ReadAsync(bytes.AsMemory(used, limit + 1 - used), ct);
                if (count == 0) break;
                used += count;
            }
            if (used > limit) return 413;
            body = StrictUtf8.GetString(bytes, 0, used);
        }
        finally { ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }

        var platform = Signed(body, signature, keys.WebhookSecret!);
        var connected = keys.ConnectConfigured && Signed(body, signature, keys.ConnectWebhookSecret!);
        if (!platform && !connected) return 401;

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("livemode", out var live) ||
            live.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || live.GetBoolean() != keys.Live) return 400;
        var account = StripeNotificationHandler.Text(root, "account");
        if (root.TryGetProperty("account", out var destination) && destination.ValueKind != JsonValueKind.Null &&
            !account.StartsWith("acct_", StringComparison.Ordinal)) return 400;
        var type = StripeNotificationHandler.Text(root, "type");
        if (account.Length == 0 ? !platform : !connected) return 401;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("object", out var resource) || type.Length == 0) return 400;
        return await handler.HandleAsync(type, resource, account.Length == 0 ? null : account, ct) ? 200 : 409;
    }

    private static bool Signed(string body, string signature, string secret)
    {
        try
        {
            EventUtility.ValidateSignature(body, signature, secret);
            return true;
        }
        catch (Exception e) when (e is StripeException or FormatException or ArgumentException or OverflowException
            or IndexOutOfRangeException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }
}
