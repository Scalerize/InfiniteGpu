using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using InfiniteGPU.Backend.Features.Auth.Endpoints;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Auth.Recaptcha;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string FrameHost = "auth.integration.test";
    private const string DesktopParent = "https://desktop.integration.test";

    // No outgoing socket. Even an unexpected client or URL fails inside this handler.
    private sealed class CaptchaStub(string secret) : HttpMessageHandler, IHttpClientFactory
    {
        internal int Calls;
        internal Func<CancellationToken, Task<HttpResponseMessage>> Reply = _ =>
            throw new InvalidOperationException("Unexpected verification.");

        public HttpClient CreateClient(string name)
        {
            Require(name == RecaptchaVerifier.Client);
            return new(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Require(message.RequestUri!.AbsoluteUri == "https://www.google.com/recaptcha/api/siteverify" &&
                message.Method == HttpMethod.Post && message.Headers.Authorization == null);
            var form = QueryHelpers.ParseQuery(await Present(message.Content).ReadAsStringAsync(ct));
            Require(form.Count == 2 && form["secret"] == secret && form["response"].Count == 1);
            Interlocked.Increment(ref Calls);
            return await Reply(ct);
        }
    }

    private static string NewProof() => RandomNumberGenerator.GetHexString(64);

    internal async Task RecaptchaAsync()
    {
        var site = NewProof();
        var secret = NewProof();
        using var google = new CaptchaStub(secret);
        var config = new ConfigurationBuilder().AddInMemoryCollection(database.Settings.AsEnumerable())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = NewProof(), ["Auth:AttemptsPerMinute"] = "8",
                ["Recaptcha:Enabled"] = "true", ["Recaptcha:SiteKey"] = site, ["Recaptcha:SecretKey"] = secret,
                ["Recaptcha:Hostname"] = FrameHost, ["Recaptcha:TimeoutSeconds"] = "1"
            }).Build();
        await RecaptchaChecksAsync(config, google);
        var mail = new Mailbox();
        int resolutions = 0;
        await using var app = await LoopbackHost.StartAsync(database.DbOptions, config, _ct,
            services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.AddIdentityCore<Entity.ApplicationUser>().AddSignInManager()
                    .AddEntityFrameworkStores<AppDbContext>().AddDefaultTokenProviders();
                services.AddSessionAuthentication();
                services.AddAuthHandlers();
                services.AddScoped<ApiKeyAuthenticationService>();
                services.Configure<FrontendOptions>(config.GetSection("Frontend"));
                services.Configure<FrontendOptions>(o => o.AllowedOrigins = [DesktopParent, FrontendOptions.AndroidOrigin]);
                services.AddSingleton<IHttpClientFactory>(google);
                services.AddScoped<IEmailSender>(_ =>
                {
                    Interlocked.Increment(ref resolutions);
                    return mail;
                });
            },
            host => host.MapAuthEndpoints());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = app.BaseAddress };
        using var status = await http.GetAsync("/api/auth/recaptcha", _ct);
        Require(status.IsSuccessStatusCode && status.Headers.CacheControl?.NoStore == true &&
            await status.Content.ReadAsStringAsync(_ct) == """{"enabled":true}""");
        using var frame = await http.GetAsync("/api/auth/recaptcha/frame", _ct);
        var page = await frame.Content.ReadAsStringAsync(_ct);
        var policy = frame.Headers.GetValues("Content-Security-Policy").Single();
        Require(frame.IsSuccessStatusCode && frame.Headers.CacheControl?.NoStore == true && page.Contains(site) &&
            !page.Contains(secret) && policy.Contains($"frame-ancestors {DesktopParent} {FrontendOptions.AndroidOrigin};") &&
            policy.Contains("script-src 'nonce-") && page.Contains("event.source !== parent") &&
            page.Contains(".grecaptcha-badge { visibility: hidden; }"));
        using var again = await http.GetAsync("/api/auth/recaptcha/frame", _ct);
        Require(policy != again.Headers.GetValues("Content-Security-Policy").Single());
        Console.WriteLine("PASS reCAPTCHA status, CSP, nonce rotation, private frame and no secret in HTML.");

        async Task<string> Submit(string route, string? proof, HttpStatusCode expected, string? origin = DesktopParent)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/" + route);
            // Invalid fields keep the positive path independent from email and account creation.
            request.Content = JsonContent.Create(new { email = "invalid", password = "", userName = "" });
            if (origin != null) request.Headers.Add("Origin", origin);
            if (proof != null) request.Headers.Add(RecaptchaVerifier.Header, proof);
            using var response = await http.SendAsync(request, _ct);
            Require(response.StatusCode == expected && response.Headers.CacheControl?.NoStore == true,
                $"reCAPTCHA {route} expected {expected} but got {response.StatusCode}.");
            var text = await response.Content.ReadAsStringAsync(_ct);
            Require(!text.Contains(secret) && (proof == null || !text.Contains(proof)));
            return text;
        }

        int calls = google.Calls;
        var rejection = await Submit("register", null, HttpStatusCode.BadRequest);
        Require(await Submit("login", NewProof(), HttpStatusCode.BadRequest, null) == rejection);
        Require(await Submit("login", NewProof(), HttpStatusCode.BadRequest, DesktopParent + ".other.test") == rejection);
        Require(google.Calls == calls);
        google.Reply = _ => CaptchaReply(DateTimeOffset.UtcNow, "login");
        Require(await Submit("register", NewProof(), HttpStatusCode.BadRequest) == rejection);
        var proof = NewProof();
        await Submit("login", proof, HttpStatusCode.Unauthorized, FrontendOptions.AndroidOrigin);
        Require(await Submit("login", proof, HttpStatusCode.BadRequest) == rejection && google.Calls == calls + 2);
        google.Reply = _ => CaptchaReply(DateTimeOffset.UtcNow, "register");
        Require(await Submit("register", NewProof(), HttpStatusCode.BadRequest) != rejection);
        google.Reply = _ => throw new HttpRequestException();
        await Submit("login", NewProof(), HttpStatusCode.ServiceUnavailable);
        await Submit("register", NewProof(), HttpStatusCode.TooManyRequests);
        Require(google.Calls == calls + 4 && mail.Sent == 0 && resolutions == 0);
        Console.WriteLine("PASS HTTP login and registration, parent origin, both actions, replay, outage, no mail and 429 before verification.");
    }

    private static Task<HttpResponseMessage> CaptchaReply(DateTimeOffset time, string action = "login",
        string host = FrameHost, double? score = 0.5, bool success = true) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { success, score, action, hostname = host, challenge_ts = time })
        });
}
