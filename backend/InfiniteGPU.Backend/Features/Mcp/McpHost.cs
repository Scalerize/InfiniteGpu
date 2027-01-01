using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using static InfiniteGPU.Mcp.ServerSettings;

namespace InfiniteGPU.Mcp;

internal static class McpHost
{
    private const string Policy = "mcp";
    private const string Path = "/mcp";

    internal static void AddPublicMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddKeyedSingleton<HttpMessageHandler>(Policy, (_, _) => PublicApi.Transport());
        services.AddKeyedSingleton<HttpClient>(Policy, (provider, _) =>
            new HttpClient(provider.GetRequiredKeyedService<HttpMessageHandler>(Policy), disposeHandler: false)
                { Timeout = Timeout.InfiniteTimeSpan });
        services.AddSingleton<PublicApi>();
        services.AddSingleton<Transfers>();
        services.AddSingleton<Tools>();
        services.AddRateLimiter(options => options.AddConcurrencyLimiter(Policy, limit =>
        {
            limit.PermitLimit = MaxConcurrent;
            limit.QueueLimit = 0;
        }));
        services.AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation
            {
                Name = "infinitegpu",
                Version = typeof(McpHost).Assembly.GetName().Version!.ToString()
            };
            options.ServerInstructions = "Inspect or quote first. Get explicit approval for each billable request. Keep the same replay identity on transport retries. Never auto-execute tools returned by a model.";
        })
        .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
        .WithListToolsHandler((r, ct) => r.Services!.GetRequiredService<Tools>().ListAsync(r, ct))
        .WithCallToolHandler((r, ct) => r.Services!.GetRequiredService<Tools>().CallAsync(r, ct));
        // SDK tracing can contain the raw request, tool arguments or model outputs.
        services.AddLogging(logging => logging.AddFilter("ModelContextProtocol", LogLevel.None));
    }

    internal static void ProtectPublicMcp(this WebApplication app)
    {
        var origins = app.Configuration.GetSection("Frontend:AllowedOrigins").Get<string[]>() ?? [];
        app.UseWhen(context => context.Request.Path.StartsWithSegments(Path), branch => branch.Use(async (http, next) =>
        {
            var request = http.Request;
            http.Response.Headers.CacheControl = "private, no-store";
            if (!request.IsHttps || !string.Equals(request.Host.Host, ApiHost, StringComparison.OrdinalIgnoreCase) ||
                request.Host.Port is not (null or 443) || request.QueryString.HasValue ||
                request.Headers.TryGetValue("Origin", out var from) && (from.Count != 1 ||
                    from[0] != ApiOrigin && !origins.Contains(from[0], StringComparer.Ordinal)))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var limit = request.Path.StartsWithSegments(Path + "/transfers") ? MaxTransferBytes : RequestLimitBytes;
            if (request.ContentLength > limit)
            {
                http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = limit;
            await next();
        }));
    }

    internal static void MapPublicMcp(this WebApplication app)
    {
        var key = new AuthorizeAttribute { AuthenticationSchemes = CompletionAuthentication.SchemeName };
        app.MapMcp(Path).RequireAuthorization(key).RequireRateLimiting(Policy).ExcludeFromDescription();
        app.MapMethods(Path + "/transfers/{id}", ["GET", "PUT"], TransferAsync)
            .RequireAuthorization(key).RequireRateLimiting(Policy).ExcludeFromDescription();
    }

    private static async Task TransferAsync(HttpContext context, string id, Transfers files,
        [FromKeyedServices(Policy)] HttpClient http, CancellationToken ct)
    {
        try
        {
            var identity = Principal.Current(context);
            bool put = HttpMethods.IsPut(context.Request.Method);
            var range = context.Request.GetTypedHeaders().Range;
            if (range != null && (put || range.Unit != "bytes" || range.Ranges.Count != 1 ||
                range.Ranges.Single() is not { From: >= 0, To: null })) throw new ApiFailure(416);
            long count = put ? context.Request.ContentLength ?? throw new ApiFailure(411) : range?.Ranges.Single().From ?? 0;
            await files.CopyAsync(http, identity, id, put, count, context.Request.Body, context.Response.Body, length =>
            {
                context.Response.StatusCode = put ? 204 : count > 0 ? 206 : 200;
                if (put) return;
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = length;
                context.Response.Headers.ContentDisposition = "attachment";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                if (count > 0) context.Response.Headers.ContentRange =
                    FormattableString.Invariant($"bytes {count}-{count + length - 1}/{count + length}");
            }, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (context.Response.HasStarted) context.Abort();
            else context.Response.StatusCode = ex is ApiFailure failure ? failure.Status : 502;
        }
    }
}
