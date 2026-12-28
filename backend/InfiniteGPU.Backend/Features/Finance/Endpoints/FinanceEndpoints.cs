using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Finance.Application;
using InfiniteGPU.Backend.Features.Finance.Commands;
using InfiniteGPU.Backend.Features.Finance.Handlers;
using InfiniteGPU.Backend.Features.Finance.Queries;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Finance.Endpoints;

public static class FinanceEndpoints
{
    public static void MapFinanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/finance").WithTags("Finance").RequireAuthorization()
            .RequireRateLimiting(FinanceAdmission.Requests)
            .WithMetadata(new RequestSizeLimitAttribute(4096))
            .AddEndpointFilter(AuditAsync);
        group.MapGet("/summary", SummaryAsync).WithName("GetFinanceSummary");
        group.MapGet("/ledger", LedgerAsync).WithName("GetFinanceLedger");
        group.MapPost("/topup", StartTopUpAsync).WithName("ProcessTopUp");
        group.MapPost("/topup/{id:guid}/confirm", ConfirmTopUpAsync).WithName("ConfirmTopUp");
        group.MapPost("/connect", SetupAsync).WithName("SetupStripeConnect");
        group.MapPost("/settlement", CreateSettlementAsync).WithName("CreateSettlement");
    }

    private static async Task<IResult> SummaryAsync(ClaimsPrincipal principal, GetFinanceSummaryQueryHandler handler,
        CancellationToken ct)
    {
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();
        var summary = await handler.Handle(new GetFinanceSummaryQuery(user), ct);
        return summary is null ? Results.Forbid() : Results.Ok(summary);
    }

    private static async Task<IResult> LedgerAsync(ClaimsPrincipal principal, GetFinanceSummaryQueryHandler handler,
        string cursor, CancellationToken ct)
    {
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();
        if (cursor.Length is 0 or > 1024) return Results.BadRequest();
        var page = await handler.NextPage(user, cursor, ct);
        return page is null ? Results.BadRequest() : Results.Ok(page);
    }

    private static async Task<IResult> StartTopUpAsync(ClaimsPrincipal principal, [FromBody] AmountRequest request,
        HttpRequest http, IOptions<StripeKeys> keys, ProcessPaymentCommandHandler handler, CancellationToken ct)
    {
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();
        if (http.Headers.TryGetValue("X-InfiniteGPU-Stripe-Mode", out var mode) &&
            (mode.Count != 1 || !keys.Value.MatchesCheckoutMode(mode[0])))
            return Results.Json(new
            {
                code = "stripe_mode_unavailable",
                error = "Payments are temporarily unavailable while the service is being updated. Please try again later."
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        return Http(await handler.StartAsync(new ProcessPaymentCommand(user, request.RequestId, request.Amount), ct));
    }

    private static async Task<IResult> ConfirmTopUpAsync(ClaimsPrincipal principal, Guid id,
        ProcessPaymentCommandHandler handler, CancellationToken ct)
    {
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();
        return Http(await handler.ConfirmAsync(new ConfirmPaymentCommand(user, id), ct));
    }

    private static async Task<IResult> SetupAsync(ClaimsPrincipal principal, [FromBody] SetupRequest request,
        CreateSettlementCommandHandler handler, CancellationToken ct)
    {
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();
        return Http(await handler.SetupAsync(new SetupPayoutCommand(user, request.Country), ct));
    }

    private static async Task<IResult> CreateSettlementAsync(ClaimsPrincipal principal, [FromBody] AmountRequest request,
        CreateSettlementCommandHandler handler, CancellationToken ct)
    {
        var user = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Results.Unauthorized();
        return Http(await handler.Handle(new CreateSettlementCommand(user, request.RequestId, request.Amount)
            { SessionVersion = principal.FindFirstValue(JwtService.StampClaim) }, ct));
    }

    private static IResult Http<T>(FinanceResult<T> result) where T : class
    {
        if (result.Value is not null) return Results.Ok(result.Value);
        var body = new { error = result.Error };
        return result.Failure switch
        {
            FinanceFailure.Conflict => Results.Conflict(body),
            FinanceFailure.Unavailable => Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.BadRequest(body)
        };
    }

    private static async ValueTask<object?> AuditAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (http.Request.Headers.TryGetValue("Origin", out var origins))
        {
            if (origins.Count != 1 || !http.RequestServices.GetRequiredService<IOptions<FrontendOptions>>().Value
                .AllowedOrigins.Contains(origins[0], StringComparer.OrdinalIgnoreCase)) return Results.Forbid();
            if (string.Equals(origins[0], FrontendOptions.AndroidOrigin, StringComparison.OrdinalIgnoreCase) &&
                !HttpMethods.IsGet(http.Request.Method)) return Results.Forbid();
        }
        if (HttpMethods.IsGet(http.Request.Method)) return await next(context);
        if (http.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } owner)
            return Results.Unauthorized();
        if (!http.RequestServices.GetRequiredService<FinanceAdmission>().Admit(owner))
        {
            http.Response.Headers.RetryAfter = "60";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        var operation = http.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? "Finance";
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("InfiniteGPU.Finance");
        var started = Stopwatch.GetTimestamp();
        logger.LogInformation(new EventId(7220, "FinanceStarted"), "Starting {Operation}", operation);
        var status = 500;
        try
        {
            var result = await next(context);
            if (result is IValueHttpResult { Value: PaymentReceipt { ClientSecret: not null } or PayoutSetup { Url: not null } }
                && !await SessionStore.MatchesAsync(http.RequestServices.GetRequiredService<AppDbContext>(), owner,
                    http.User.FindFirstValue(JwtService.StampClaim), http.RequestAborted))
            {
                status = StatusCodes.Status401Unauthorized;
                return Results.Unauthorized();
            }
            status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
            return result;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            status = 499;
            throw;
        }
        finally
        {
            logger.LogInformation(new EventId(7221, "FinanceFinished"),
                "{Operation} ended with HTTP {StatusCode} in {ElapsedMs} ms",
                operation, status, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record AmountRequest(Guid RequestId, decimal Amount);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record SetupRequest(string? Country);
}
