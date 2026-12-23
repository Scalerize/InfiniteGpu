using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using InfiniteGPU.Backend.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Acquisition;

internal static class AcquisitionEndpoints
{
    private const string Policy = "Acquisition";
    internal sealed record Visit(string Browser, bool Consent, string Page, Dictionary<string, string>? Parameters);
    internal sealed record BrowserRequest(string Browser);
    internal sealed record Download(string Browser, string Code);
    internal sealed record Launch(string Code);
    private static readonly HashSet<string> Fields = [
        "gclid", "gbraid", "wbraid", "utm_campaign", "utm_source", "utm_medium", "utm_content", "utm_term",
        "campaignid", "adgroupid", "creative", "matchtype", "network", "device", "loc_physical_ms", "variant"
    ];

    internal static void AddAcquisition(this IServiceCollection services, IConfiguration config)
    {
        var origins = config.GetSection("Frontend:NetworkStatsOrigins").Get<string[]>() ?? [];
        services.AddCors(o => o.AddPolicy(Policy, p => p.WithOrigins(origins).WithMethods("POST").WithHeaders("Content-Type")));
        services.AddRateLimiter(o => o.AddPolicy(Policy, http => RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) })));
        services.AddHttpClient(Policy, client => client.Timeout = TimeSpan.FromSeconds(15))
            .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            { AllowAutoRedirect = false, UseCookies = false });
        services.AddHostedService<AcquisitionWorker>();
    }

    internal static void MapAcquisition(this WebApplication app)
    {
        var api = app.MapGroup("/api/acquisition").WithTags(Policy)
            .RequireRateLimiting(Policy).WithMetadata(new RequestSizeLimitAttribute(8192))
            .AddEndpointFilter(async (ctx, next) =>
            {
                ctx.HttpContext.Response.Headers.CacheControl = "private, no-store";
                return await next(ctx);
            });
        var origins = app.Configuration.GetSection("Frontend:NetworkStatsOrigins").Get<string[]>() ?? [];
        var web = api.MapGroup("").RequireCors(Policy).AllowAnonymous().AddEndpointFilter(async (ctx, next) =>
        {
            if (ctx.HttpContext.Request.Headers.TryGetValue("Origin", out var origin) &&
                (origin.Count != 1 || !origins.Contains(origin[0], StringComparer.OrdinalIgnoreCase)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await next(ctx);
        });
        web.MapPost("/visit", VisitAsync);
        web.MapPost("/download", DownloadAsync);
        web.MapPost("/forget", async (BrowserRequest input, AppDbContext db, CancellationToken ct) =>
        {
            if (AcquisitionSession.Digest(input.Browser) is { } hash)
                await db.AcquisitionSessions.Where(s => s.BrowserHash == hash).ExecuteDeleteAsync(ct);
            return Results.NoContent();
        });
        api.MapPost("/launch", (Launch input, AppDbContext db, CancellationToken ct) =>
        {
            var hash = AcquisitionSession.Digest(input.Code);
            return RecordAsync(db.AcquisitionSessions.Where(s => hash != null && s.CodeHash == hash &&
                s.CodeUntil > DateTime.UtcNow && s.UserId == null), db, "launch", ct);
        }).AllowAnonymous();
        api.MapPost("/sharing", (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        {
            var id = user.FindFirstValue(ClaimTypes.NameIdentifier);
            return RecordAsync(db.AcquisitionSessions.Where(s => id != null && s.UserId == id), db, "sharing", ct);
        }).RequireAuthorization();
        api.MapDelete("/me", async (ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        {
            var id = user.FindFirstValue(ClaimTypes.NameIdentifier);
            await db.AcquisitionSessions.Where(s => id != null && s.UserId == id).ExecuteDeleteAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization();
    }

    private static async Task<IResult> VisitAsync(Visit input, AppDbContext db, CancellationToken ct)
    {
        if (!input.Consent || AcquisitionSession.Digest(input.Browser) is not { } hash ||
            input.Page is not ("/" or "/index.html" or "/providers.html" or "/requesters.html") ||
            input.Parameters is null) return Results.BadRequest();
        var values = input.Parameters.Where(p => Fields.Contains(p.Key) && p.Value is { Length: > 0 and <= 256 } &&
            (p.Key switch
            {
                "gclid" or "gbraid" or "wbraid" => p.Value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
                "campaignid" or "adgroupid" or "creative" or "loc_physical_ms" =>
                    p.Value.Length <= 32 && p.Value.All(char.IsAsciiDigit),
                _ => p.Value.All(c => char.IsAsciiLetterOrDigit(c) || "-_. +~".Contains(c))
            })).ToDictionary();
        if (values.Count == 0) return Results.BadRequest();
        var now = DateTime.UtcNow;
        var session = await db.AcquisitionSessions.Include(s => s.Touchpoints)
            .SingleOrDefaultAsync(s => s.BrowserHash == hash, ct);
        if (session is null)
        {
            session = new() { BrowserHash = hash, ConsentUtc = now, ExpiresUtc = now.AddDays(90) };
            db.AcquisitionSessions.Add(session);
        }
        else if (session.ExpiresUtc <= now || session.UserId != null || session.Touchpoints.Count >= 30)
            return Results.Conflict();
        var campaign = values.GetValueOrDefault("campaignid") ?? values.GetValueOrDefault("utm_campaign");
        var ad = values.GetValueOrDefault("creative");
        db.AcquisitionTouchpoints.Add(new() {
            SessionId = session.Id, ArrivedUtc = now, Page = input.Page, Parameters = JsonSerializer.Serialize(values),
            Campaign = campaign?.Length <= 128 ? campaign : null, Ad = ad?.Length <= 32 ? ad : null });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.SqlClient.SqlException
            { Number: 2601 or 2627 or 547 }) { return Results.Conflict(); }
        return Results.NoContent();
    }

    private static async Task<IResult> DownloadAsync(Download input, AppDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (AcquisitionSession.Digest(input.Browser) is not { } hash ||
            AcquisitionSession.Digest(input.Code) is not { } code || hash == code) return Results.BadRequest();
        var query = db.AcquisitionSessions.Where(s => s.BrowserHash == hash && s.UserId == null && s.ExpiresUtc > now);
        int count;
        try
        {
            count = await query.ExecuteUpdateAsync(set => set.SetProperty(s => s.CodeHash, code)
                .SetProperty(s => s.CodeUntil, now.AddHours(24)), ct);
        }
        catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number is 2601 or 2627) { return Results.Conflict(); }
        if (count == 0) return Results.NotFound();
        return await RecordAsync(query, db, "download", ct);
    }

    private static async Task<IResult> RecordAsync(IQueryable<AcquisitionSession> query, AppDbContext db,
        string name, CancellationToken ct)
    {
        var id = await query.Where(s => s.ExpiresUtc > DateTime.UtcNow && !s.Events.Any(e => e.Name == name))
            .Select(s => (Guid?)s.Id).SingleOrDefaultAsync(ct);
        if (id.HasValue)
        {
            db.AcquisitionEvents.Add(new() { SessionId = id.Value, Name = name, OccurredUtc = DateTime.UtcNow });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.SqlClient.SqlException
                { Number: 2601 or 2627 or 547 }) { /* concurrent event or withdrawal */ }
        }
        return Results.NoContent();
    }
}
