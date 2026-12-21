using System.Net;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private enum Outcome
    {
        Hold, Valid, WrongHost, BadNonce, Duplicate, IgnoredFor, Insecure, MissingFor,
        ChangedReceipt, InvalidStatus, Redirect, Late, LostConnection
    }

    private sealed class ProbeTime : TimeProvider
    {
        private long _extra;
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _extra);
        public void Advance(int seconds) => Interlocked.Add(ref _extra, seconds * TimestampFrequency);
    }

    // Only the test transport sees the synthetic Azure name. All HTTP sockets opened in
    // this fixture target a previously started Kestrel endpoint on 127.0.0.1 or ::1.
    private sealed class ProbeRig
    {
        internal const string Host = "synthetic-hash.westus3-01.azurewebsites.net";
        internal const string Inspect = "/_synthetic/remote";
        private readonly TaskCompletionSource _bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Captured = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ProbeTime Time = new();
        internal Outcome Mode;
        internal Uri Peer = null!;
        internal int Calls;

        internal void Configure(ConfigurationManager settings)
        {
            settings["Proxy:AppServiceHost"] = Host;
            settings["WEBSITE_HOSTNAME"] = Host;
            settings["WEBSITE_INSTANCE_ID"] = "synthetic-instance";
            settings["FORWARDEDHEADERS_ENABLED"] = "true";
        }

        internal void ReplaceTransport(IServiceCollection services)
        {
            services.AddSingleton<TimeProvider>(Time);
            services.AddHttpClient(AppServiceIngress.Client)
                .ConfigurePrimaryHttpMessageHandler((handler, _) =>
                {
                    // Inspect the product transport, then substitute the offline relay before
                    // it can make a single connection. Certificate verification is the OS default.
                    Require(handler is SocketsHttpHandler
                    {
                        AllowAutoRedirect: false, UseProxy: false, UseCookies: false,
                        MaxConnectionsPerServer: 1, ActivityHeadersPropagator: null,
                        SslOptions.RemoteCertificateValidationCallback: null
                    });
                    handler.Dispose();
                })
                .ConfigurePrimaryHttpMessageHandler(() => new Relay(this));
        }

        internal void InspectRequests(WebApplication app)
        {
            app.MapGet(Inspect, (HttpContext http) => $"{http.Request.Scheme}|{http.Connection.RemoteIpAddress}");
        }

        internal void Bind(Uri peer)
        {
            Require(peer.IsLoopback && peer.Scheme == "http");
            Peer = peer;
            _bound.TrySetResult();
        }

        internal static HttpClient Local(Uri peer)
        {
            Require(peer.IsLoopback && peer.Scheme == "http");
            return new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false, UseProxy = false, AllowAutoRedirect = false
            }) { BaseAddress = peer, Timeout = TimeSpan.FromSeconds(8) };
        }

        private sealed class Relay(ProbeRig rig) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Require(request.RequestUri == new Uri($"https://{Host}{AppServiceIngress.Path}") &&
                    request.Method == HttpMethod.Post && request.Content == null);
                Require(request.Headers.Authorization == null && !request.Headers.Contains("Cookie"));
                var challenge = request.Headers.GetValues(AppServiceIngress.ChallengeHeader).Single();
                Require(challenge.Length == 64 && challenge.All(char.IsAsciiHexDigit));
                string sentinel = request.Headers.GetValues("X-Forwarded-For").Single();
                Require(sentinel == "192.0.2.199");
                Interlocked.Increment(ref rig.Calls);
                await rig._bound.Task.WaitAsync(ct);
                var outcome = rig.Mode;
                using var http = Local(rig.Peer);
                HttpRequestMessage Forward()
                {
                    var copy = new HttpRequestMessage(HttpMethod.Post, AppServiceIngress.Path);
                    copy.Headers.Host = outcome == Outcome.WrongHost ? "elsewhere.invalid" : Host;
                    copy.Headers.Add(AppServiceIngress.ChallengeHeader, outcome == Outcome.BadNonce ? new string('0', 64) : challenge);
                    if (outcome == Outcome.Duplicate) copy.Headers.Add(AppServiceIngress.ChallengeHeader, challenge);
                    if (outcome != Outcome.MissingFor)
                        copy.Headers.Add("X-Forwarded-For", outcome == Outcome.IgnoredFor ? sentinel : $"{sentinel}, 203.0.113.15:5151");
                    copy.Headers.Add("X-Forwarded-Proto", outcome == Outcome.Insecure ? "http" : "https");
                    return copy;
                }

                using var message = Forward();
                var result = await http.SendAsync(message, ct);
                result.RequestMessage = request;
                Require(result.Headers.CacheControl is { NoStore: true, Private: true });
                if (outcome is Outcome.WrongHost or Outcome.BadNonce or Outcome.Duplicate or
                        Outcome.IgnoredFor or Outcome.Insecure or Outcome.MissingFor)
                {
                    Require(result.StatusCode == HttpStatusCode.NotFound && !result.Headers.Contains(AppServiceIngress.ReceiptHeader));
                    return result;
                }
                Require(result.StatusCode == HttpStatusCode.NoContent &&
                    result.Headers.GetValues(AppServiceIngress.ReceiptHeader).Single() != challenge);
                using var replay = Forward();
                using var duplicate = await http.SendAsync(replay, ct);
                Require(duplicate.StatusCode == HttpStatusCode.NotFound &&
                    !duplicate.Headers.Contains(AppServiceIngress.ReceiptHeader));
                switch (outcome)
                {
                    case Outcome.Hold:
                        rig.Captured.TrySetResult();
                        await rig.Release.Task.WaitAsync(ct);
                        break;
                    case Outcome.ChangedReceipt:
                        result.Headers.Remove(AppServiceIngress.ReceiptHeader);
                        result.Headers.Add(AppServiceIngress.ReceiptHeader, challenge);
                        break;
                    case Outcome.InvalidStatus:
                        result.StatusCode = HttpStatusCode.OK;
                        break;
                    case Outcome.Redirect:
                        result.StatusCode = HttpStatusCode.Redirect;
                        result.Headers.Location = new Uri("https://elsewhere.invalid/");
                        break;
                    case Outcome.Late:
                        rig.Time.Advance(40);
                        break;
                    case Outcome.LostConnection:
                        result.Dispose();
                        throw new HttpRequestException("Synthetic handshake interrupted.");
                }
                return result;
            }
        }
    }
}
