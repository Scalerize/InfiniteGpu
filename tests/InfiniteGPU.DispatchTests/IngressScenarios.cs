using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task RunIngressAsync()
    {
        await SeedAsync();
        await AppServiceChecksAsync(new FakeGateway());
    }

    private static void IngressConfiguration()
    {
        static AppServiceIngressOptions Load(string host, string? approved, bool isAzure = true,
            bool alternate = false, bool manual = false)
        {
            var config = new ConfigurationManager();
            config["Proxy:AppServiceHost"] = host;
            if (isAzure) config["WEBSITE_INSTANCE_ID"] = "mock";
            if (manual) config["Proxy:KnownProxies:0"] = "127.0.0.1";
            config[alternate ? "WEBSITE_DEFAULT_HOSTNAME" : "WEBSITE_HOSTNAME"] = approved;
            return AppServiceIngressOptions.Load(config);
        }
        const string plain = "synthetic.azurewebsites.net";
        Require(Load("", null, false).AppServiceHost.Length == 0);
        Require(Load(plain, plain).AppServiceHost == plain);
        Require(Load(ProbeRig.Host, ProbeRig.Host, alternate: true).AppServiceHost == ProbeRig.Host);
        foreach (var host in new[] { "https://" + plain, "127.0.0.1", "localhost", "link.invalid", "synthetic.scm.azurewebsites.net",
            plain + ".", plain + "/extra", plain + ":443", plain + "#fragment", "a@" + plain, "\\" + plain,
            plain + "?target", " one.azurewebsites.net", "x.y.z.azurewebsites.net", "a_b.azurewebsites.net",
            "bad..azurewebsites.net", "-c.azurewebsites.net", "c-.azurewebsites.net", "非.azurewebsites.net" })
            Reject(() => Load(host, host));
        Reject(() => Load(plain, ProbeRig.Host));
        Reject(() => Load(plain, plain, false));
        Reject(() => Load(plain, plain, manual: true));
        Require(new[] { 1, 2, 4, 8, 16, 32, 64, 128, 256, 300, 300, 300 }.Select(i => TimeSpan.FromSeconds(i))
            .SequenceEqual(Enumerable.Range(1, 12).Select(i => AppServiceProbeWorker.NextDelay(i, 300))));
        Console.WriteLine("PASS exact classic and regional hostnames, explicit opt-in, no mixed modes, backoff capped at 5 min.");

        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Accepted an invalid ingress configuration.");
        }
    }

    private async Task AppServiceChecksAsync(FakeGateway gateway)
    {
        IngressConfiguration();
        var rig = new ProbeRig();
        await using var app = await StartHostAsync(gateway, false, rig);
        try
        {
            var verifier = app.Services.GetRequiredService<AppServiceIngress>();
            var readiness = app.Services.GetRequiredService<IIngressReadiness>();
            var forwarding = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>();
            Require(ReferenceEquals(verifier, readiness) && forwarding.Value.ForwardedHeaders == ForwardedHeaders.None);
            Uri Local(AddressFamily family) => app.Urls.Select(x => new Uri(x))
                .Single(x => IPAddress.Parse(x.Host).AddressFamily == family);
            Uri first = Local(AddressFamily.InterNetwork), second = Local(AddressFamily.InterNetworkV6);
            using var ipv4 = ProbeRig.Local(first);
            using var ipv6 = ProbeRig.Local(second);
            rig.Bind(first);
            await rig.Captured.Task.WaitAsync(TimeSpan.FromSeconds(8), _ct);
            Require(!readiness.IsVerified && !await verifier.VerifyAsync(_ct) && rig.Calls == 1);
            await ReadyAsync(ipv4, false);
            await InspectAsync(ipv4, "http|127.0.0.1");
            await SocketsAsync(ipv4, false);
            var forgeries = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => ForgeAsync(ipv4)));
            Require(forgeries.All(code => code == HttpStatusCode.NotFound) && !readiness.IsVerified && rig.Calls == 1);
            rig.Release.TrySetResult();
            for (int attempt = 0; attempt < 100 && !readiness.IsVerified; ++attempt)
                await Task.Delay(TimeSpan.FromMilliseconds(20), _ct);
            Require(readiness.IsVerified && rig.Calls == 1);
            await ReadyAsync(ipv4, true);
            await InspectAsync(ipv4, "https|203.0.113.72");
            await InspectAsync(ipv6, "http|::1");
            await CheckAddressFamiliesAsync(verifier);
            await ProxyChecksAsync(ipv4, true);
            await ProxyChecksAsync(ipv6, false);
            await SocketsAsync(ipv4, true);
            await SocketsAsync(ipv4, false, "http");
            await SocketsAsync(ipv4, false, "https, http");
            await SocketsAsync(ipv4, true, "http, https");
            await SocketsAsync(ipv6, false);
            Console.WriteLine("PASS no trust during an incomplete return, private probe, both WebSockets and one-hop client IP checks.");

            rig.Bind(second);
            foreach (var mode in Enum.GetValues<Outcome>().Except([Outcome.Valid, Outcome.Hold, Outcome.LostConnection]))
            {
                rig.Mode = mode;
                Require(!await verifier.VerifyAsync(_ct));
                Require(readiness.IsVerified);
            }
            rig.Mode = Outcome.LostConnection;
            await ThrowsAsync<HttpRequestException>(() => verifier.VerifyAsync(_ct));
            await InspectAsync(ipv4, "https|203.0.113.72");
            await InspectAsync(ipv6, "http|::1");
            Console.WriteLine("PASS malformed, replayed and unconfirmed receipts, stale return, unchanged client sentinel and lost response.");

            rig.Mode = Outcome.Valid;
            Require(await verifier.VerifyAsync(_ct));
            await InspectAsync(ipv6, "https|203.0.113.72");
            await InspectAsync(ipv4, "http|127.0.0.1");
            await SocketsAsync(ipv6, true);
            await SocketsAsync(ipv4, false);
            rig.Time.Advance(901);
            Require(!readiness.IsVerified);
            await ReadyAsync(ipv6, false);
            await InspectAsync(ipv6, "http|::1");
            await SocketsAsync(ipv6, false);
            Require(await verifier.VerifyAsync(_ct));
            await ReadyAsync(ipv6, true);
            Console.WriteLine("PASS exact peer rotation, expiry after 15 min, re-verification and readiness on two Kestrel loopback sockets.");
        }
        finally
        {
            rig.Release.TrySetResult();
            await app.StopAsync(CancellationToken.None);
        }
    }

    private static async Task CheckAddressFamiliesAsync(AppServiceIngress verifier)
    {
        foreach (var address in new[] { IPAddress.Loopback.MapToIPv6(), IPAddress.Parse("127.0.0.5"), null })
        {
            var http = new DefaultHttpContext();
            http.Connection.RemoteIpAddress = address;
            http.Request.Scheme = "http";
            http.Request.Host = new HostString("initial.invalid");
            http.Request.Headers["X-Forwarded-Host"] = "untrusted.invalid";
            http.Request.Headers["X-Forwarded-Proto"] = "https";
            http.Request.Headers["X-Forwarded-For"] = "203.0.113.52, [2001:db8::700]:4510";
            await verifier.HandleAsync(http, _ => Task.CompletedTask);
            Require(http.Request.Host.Host == "initial.invalid");
            if (address?.IsIPv4MappedToIPv6 == true)
                Require(http.Request.IsHttps && http.Connection.RemoteIpAddress?.ToString() == "2001:db8::700");
            else
                Require(!http.Request.IsHttps && Equals(http.Connection.RemoteIpAddress, address));
        }
    }

    private async Task<HttpStatusCode> ForgeAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, AppServiceIngress.Path);
        request.Headers.Host = ProbeRig.Host;
        request.Headers.Add(AppServiceIngress.ChallengeHeader, RandomNumberGenerator.GetHexString(64));
        request.Headers.Add("X-Forwarded-For", "203.0.113.5");
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var result = await client.SendAsync(request, _ct);
        Require(!result.Headers.Contains(AppServiceIngress.ReceiptHeader));
        return result.StatusCode;
    }

    private async Task InspectAsync(HttpClient client, string expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ProbeRig.Inspect);
        request.Headers.Add("X-Forwarded-For", "192.0.2.13, 203.0.113.72:55123");
        request.Headers.Add("X-Forwarded-Proto", "http, https");
        using var result = await client.SendAsync(request, _ct);
        Require(result.IsSuccessStatusCode && await result.Content.ReadAsStringAsync(_ct) == expected);
    }

    private async Task SocketsAsync(HttpClient client, bool accepted, string scheme = "https")
    {
        foreach (var path in new[] { "/api/tasks/language/session", "/api/tasks/language/link/1" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Forwarded-For", "192.0.2.2, 203.0.113.72");
            request.Headers.Add("X-Forwarded-Proto", scheme);
            request.Headers.Add("Connection", "Upgrade");
            request.Headers.Add("Upgrade", "websocket");
            request.Headers.Add("Sec-WebSocket-Version", "13");
            request.Headers.Add("Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
            using var result = await client.SendAsync(request, _ct);
            // Once secure, these requests reach the real broker and are refused only for
            // the missing short-lived execution ticket. An unverified upgrade stops earlier.
            Require(result.StatusCode == (accepted ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable));
        }
    }

    private async Task ReadyAsync(HttpClient client, bool expected)
    {
        using var live = await client.GetAsync("/health/live", _ct);
        using var ready = await client.GetAsync("/health/ready", _ct);
        Require(live.IsSuccessStatusCode && ready.StatusCode ==
            (expected ? HttpStatusCode.NoContent : HttpStatusCode.ServiceUnavailable));
    }
}
