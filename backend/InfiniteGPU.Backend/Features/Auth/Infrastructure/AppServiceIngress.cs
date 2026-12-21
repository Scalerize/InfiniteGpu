using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

/// <summary>Single-instance App Service only. Observe the raw TCP peer, then publish an
/// immutable one-hop policy only after the correlated HTTPS response has arrived.</summary>
internal sealed class AppServiceIngress(IOptions<AppServiceIngressOptions> options, TimeProvider time,
    IHttpClientFactory clients) : IIngressReadiness
{
    internal const string Path = "/_infinitegpu/ingress";
    internal const string Client = "InfiniteGpuIngress";
    internal const string ChallengeHeader = "X-InfiniteGPU-Challenge";
    internal const string ReceiptHeader = "X-InfiniteGPU-Receipt";
    private static readonly IPAddress Sentinel = IPAddress.Parse("192.0.2.199");
    private readonly string _host = options.Value.AppServiceHost;
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(options.Value.ProbeTimeoutSeconds);
    private readonly TimeSpan _trust = TimeSpan.FromSeconds(options.Value.TrustSeconds);
    private Challenge? _pending;
    private Verified? _verified;

    private sealed record Policy(IPAddress Peer, ForwardedHeadersMiddleware Middleware);
    private sealed record Verified(long Confirmed, Policy Policy);
    private sealed class Challenge(long timestamp)
    {
        internal readonly long Started = timestamp;
        internal readonly string Value = RandomNumberGenerator.GetHexString(64);
        internal readonly string Receipt = RandomNumberGenerator.GetHexString(64);
        internal Policy? Candidate;
    }

    private Verified? Active => Volatile.Read(ref _verified) is { } current &&
        time.GetElapsedTime(current.Confirmed) < _trust ? current : null;

    public bool IsVerified => Active != null;

    internal Task HandleAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Path == Path)
        {
            Capture(http);
            return Task.CompletedTask;
        }

        if (Active is { Policy: var policy } && http.Connection.RemoteIpAddress is { } address &&
            policy.Peer.Equals(Normalize(address)))
            policy.Middleware.ApplyForwarders(http);
        // A loopback proxy is not a local test client. No cleartext socket fallback during
        // warm-up, expiry or peer rotation, even when the immediate hop itself is loopback.
        if (!http.Request.IsHttps && (http.Request.Headers.ContainsKey("Upgrade") || HttpMethods.IsConnect(http.Request.Method)))
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }
        return next(http);
    }

    private void Capture(HttpContext http)
    {
        var request = http.Request;
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        http.Response.Headers.CacheControl = "private, no-store";
        if (!HttpMethods.IsPost(request.Method) || request.QueryString.HasValue || request.ContentLength is > 0 ||
            request.Headers.ContainsKey("Transfer-Encoding") ||
            !string.Equals(request.Host.Value, _host, StringComparison.OrdinalIgnoreCase) ||
            http.Connection.RemoteIpAddress is not { } address ||
            Volatile.Read(ref _pending) is not { } attempt || time.GetElapsedTime(attempt.Started) >= _timeout ||
            request.Headers[ChallengeHeader] is not { Count: 1 } values || !Matches(values[0], attempt.Value) ||
            Volatile.Read(ref attempt.Candidate) != null) return;

        var peer = Normalize(address);
        if (!IsUnicast(peer)) return;
        var settings = new ForwardedHeadersOptions
        {
            ForwardLimit = 1,
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        };
        settings.KnownIPNetworks.Clear();
        settings.KnownProxies.Clear();
        settings.KnownProxies.Add(peer);
        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask,
            NullLoggerFactory.Instance, Options.Create(settings));

        // Run the same parser as real traffic on a copy. The edge must have supplied HTTPS
        // and replaced or appended to the documentation address sent by our own client.
        var check = new DefaultHttpContext();
        check.Connection.RemoteIpAddress = address;
        check.Request.Scheme = Uri.UriSchemeHttp;
        check.Request.Headers["X-Forwarded-For"] = request.Headers["X-Forwarded-For"];
        check.Request.Headers["X-Forwarded-Proto"] = request.Headers["X-Forwarded-Proto"];
        middleware.ApplyForwarders(check);
        if (!check.Request.IsHttps || check.Connection.RemoteIpAddress is not { } client) return;
        client = Normalize(client);
        if (!IsUnicast(client) || IPAddress.IsLoopback(client) || client.Equals(Sentinel) || client.Equals(peer) ||
            Interlocked.CompareExchange(ref attempt.Candidate, new Policy(peer, middleware), null) != null) return;

        http.Response.Headers[ReceiptHeader] = attempt.Receipt;
        http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    internal async Task<bool> VerifyAsync(CancellationToken ct)
    {
        var attempt = new Challenge(time.GetTimestamp());
        if (Interlocked.CompareExchange(ref _pending, attempt, null) != null) return false;
        try
        {
            using var client = clients.CreateClient(Client);
            var target = new Uri($"https://{_host}{Path}");
            using var request = new HttpRequestMessage(HttpMethod.Post, target);
            request.Headers.Add(ChallengeHeader, attempt.Value);
            request.Headers.Add("X-Forwarded-For", Sentinel.ToString());
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.NoContent || response.RequestMessage?.RequestUri != target ||
                !response.Headers.TryGetValues(ReceiptHeader, out var values) ||
                values.Take(2).ToArray() is not [var receipt] || !Matches(receipt, attempt.Receipt) ||
                Volatile.Read(ref attempt.Candidate) is not { } captured ||
                time.GetElapsedTime(attempt.Started) >= _timeout || ct.IsCancellationRequested) return false;
            Volatile.Write(ref _verified, new Verified(time.GetTimestamp(), captured));
            return true;
        }
        finally { Interlocked.Exchange(ref _pending, null); }
    }

    private static bool Matches(string? supplied, string expected) => supplied is { Length: 64 } &&
        CryptographicOperations.FixedTimeEquals(MemoryMarshal.AsBytes(supplied.AsSpan()), MemoryMarshal.AsBytes(expected.AsSpan()));

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsUnicast(IPAddress address) =>
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) && !address.Equals(IPAddress.Broadcast) &&
        !address.IsIPv6Multicast && (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            address.GetAddressBytes()[0] is > 0 and < 224);
}
