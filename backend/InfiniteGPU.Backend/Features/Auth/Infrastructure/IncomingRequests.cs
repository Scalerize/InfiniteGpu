using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

/// <summary>One verified reverse-proxy hop and the same exact browser origins on HTTP and WebSockets.</summary>
internal static class IncomingRequests
{
    internal static void Register(IServiceCollection services, IConfiguration config)
    {
        var origins = config.GetSection("Frontend:AllowedOrigins").Get<string[]>() ?? [];
        if (origins.Length == 0 || !origins.All(IsOrigin))
            throw new InvalidDataException("Configure exact HTTPS browser origins or local HTTP origins in Frontend:AllowedOrigins.");
        services.AddCors(options => options.AddDefaultPolicy(policy =>
            policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
        services.Configure<WebSocketOptions>(options =>
        {
            foreach (var origin in origins) options.AllowedOrigins.Add(origin);
        });

        var settings = AppServiceIngressOptions.Load(config);
        var proxies = new List<IPAddress>();
        foreach (var text in settings.KnownProxies)
        {
            if (!IPAddress.TryParse(text, out var address) ||
                !string.Equals(text, address.ToString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Each Proxy:KnownProxies entry must be an exact trusted proxy address.");
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
                throw new InvalidDataException("Each Proxy:KnownProxies entry must identify a trusted peer.");
            proxies.Add(address);
        }

        if (string.IsNullOrEmpty(settings.AppServiceHost)) services.AddSingleton<IIngressReadiness, StaticIngress>();
        else
        {
            services.AddSingleton(Options.Create(settings));
            services.AddSingleton<AppServiceIngress>();
            services.AddSingleton<IIngressReadiness>(provider => provider.GetRequiredService<AppServiceIngress>());
            services.AddHostedService<AppServiceProbeWorker>();
            services.AddHttpClient(AppServiceIngress.Client, client =>
                    client.Timeout = TimeSpan.FromSeconds(settings.ProbeTimeoutSeconds))
                .RemoveAllLoggers()
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
                    ConnectTimeout = TimeSpan.FromSeconds(settings.ProbeTimeoutSeconds / 2d),
                    ActivityHeadersPropagator = null, MaxConnectionsPerServer = 1, MaxResponseDrainSize = 0
                });
        }

        // Do not infer a trusted range from a hostname, a cloud provider, or caller-supplied headers.
        // PostConfigure also narrows the framework's optional automatic forwarded-header startup filter.
        services.PostConfigure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = proxies.Count == 0 ? ForwardedHeaders.None :
                ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            if (proxies.Count == 0) return;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var proxy in proxies) options.KnownProxies.Add(proxy);
        });
    }

    internal static void Use(WebApplication app)
    {
        if (app.Services.GetService<AppServiceIngress>() is { } ingress)
            app.Use((HttpContext context, RequestDelegate next) => ingress.HandleAsync(context, next));
        else app.UseForwardedHeaders();
    }

    private static bool IsOrigin(string? value) =>
        !string.IsNullOrEmpty(value) && !value.Contains('*') &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString() &&
        uri.UserInfo.Length == 0 && uri.GetLeftPart(UriPartial.Authority) == value &&
        (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback);
}
