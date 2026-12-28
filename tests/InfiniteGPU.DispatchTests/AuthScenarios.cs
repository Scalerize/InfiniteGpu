using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using InfiniteGPU.Backend.Features.Auth.Endpoints;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class Mailbox : IEmailSender
    {
        private readonly Channel<Uri> _messages = Channel.CreateBounded<Uri>(4);
        internal int Sent;
        internal int Registrations;
        internal bool Reject;
        private readonly ConcurrentDictionary<string, string> _codes = new(StringComparer.OrdinalIgnoreCase);
        internal string Code(string address) => _codes.TryRemove(address, out var value)
            ? value : throw new InvalidOperationException("No registration email.");

        public Task SendAsync(string to, string subject, string textBody, string? htmlBody = null,
            CancellationToken cancellationToken = default)
        {
            if (subject == "Verify your InfiniteGPU email")
            {
                if (Reject) throw new HttpRequestException("Simulated outage for " + to);
                var digits = textBody.Split('\n', StringSplitOptions.TrimEntries)
                    .Single(line => line.Length == 6 && line.All(char.IsAsciiDigit));
                _codes[to] = digits;
                Interlocked.Increment(ref Registrations);
                return Task.CompletedTask;
            }
            var link = textBody.Split('\n').Single(line => line.StartsWith("infinitegpu://", StringComparison.Ordinal));
            var url = new Uri(link.Trim());
            Require(url.Host == "reset-password" && QueryHelpers.ParseQuery(url.Query)["email"] == to);
            Interlocked.Increment(ref Sent);
            return _messages.Writer.WriteAsync(url, cancellationToken).AsTask();
        }

        public async Task<string> NextTokenAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var link = await _messages.Reader.ReadAsync(timeout.Token);
            var token = QueryHelpers.ParseQuery(link.Query)["token"].Single();
            return Present(token);
        }
    }

    private static string NewPassword() => $"Aa1!{RandomNumberGenerator.GetHexString(28)}";

    internal async Task AuthenticationAsync()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(database.Settings.AsEnumerable())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = RandomNumberGenerator.GetHexString(64), ["Auth:AttemptsPerMinute"] = "80"
            }).Build();
        await AuthGuardsAsync(config);
        var mail = new Mailbox();
        var clock = new TestClock();
        var logs = new NewsletterLogs();
        await using var app = await LoopbackHost.StartAsync(database.DbOptions, config, _ct,
            services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.AddIdentityCore<Entity.ApplicationUser>(o =>
                {
                    o.Password.RequiredLength = 8;
                    o.User.RequireUniqueEmail = true;
                    o.Lockout.MaxFailedAccessAttempts = 3;
                }).AddSignInManager().AddEntityFrameworkStores<AppDbContext>().AddDefaultTokenProviders();
                services.AddSessionAuthentication();
                services.AddAuthHandlers();
                services.AddScoped<ApiKeyAuthenticationService>();
                services.Configure<FrontendOptions>(config.GetSection("Frontend"));
                services.AddSingleton<IEmailSender>(mail);
                services.AddScoped(sp => ActivatorUtilities.CreateInstance<RegistrationCodes>(sp, clock));
                services.AddSingleton<ILoggerProvider>(logs);
            },
            host => host.MapAuthEndpoints());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = app.BaseAddress };
        using (var unauthenticated = await http.GetAsync("/api/auth/api-key", _ct))
            Require(unauthenticated.StatusCode == HttpStatusCode.Unauthorized);

        const string email = "dispatch+identity@fixtures.scalerize.fr";
        var password = NewPassword();
        var initial = await VerifiedAccountAsync(http, mail, clock, logs, email, password);

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", initial);
        using var created = await http.PostAsJsonAsync("/api/keys", new { name = "Test key", templatesOnly = false }, _ct);
        Require(created.StatusCode == HttpStatusCode.Created && created.Headers.CacheControl?.NoStore == true);
        var secret = await FieldAsync(created, "secret");
        var key = secret[..16];
        Require(secret.StartsWith("igpu_", StringComparison.Ordinal) && secret.Length >= 48);
        using var oldProfile = await http.GetAsync("/api/auth/api-key", _ct);
        Require(oldProfile.StatusCode == HttpStatusCode.NotFound);
        Require(await ReadKeyAsync(http) == key);
        await ProfileAsync(http);

        http.DefaultRequestHeaders.Authorization = null;
        var unknown = await RejectLoginAsync(http, "unregistered@example.invalid", password);
        for (var attempt = 0; attempt < 3; attempt++)
            Require(await RejectLoginAsync(http, email, NewPassword()) == unknown);
        Require(await RejectLoginAsync(http, email, password) == unknown);
        var old = await ForgotAsync(http, "unregistered@example.invalid");
        Require(await ForgotAsync(http, email.ToUpperInvariant()) == old);
        Require(await ForgotAsync(http, email) == old);
        var token = await mail.NextTokenAsync(_ct);
        Require(mail.Sent == 1);

        var newer = NewPassword();
        var body = new { email, token, newPassword = newer };
        using (var rejected = await http.PostAsJsonAsync("/api/auth/reset-password",
            new { email, token = "invalid", newPassword = newer }, _ct))
            Require(rejected.StatusCode == HttpStatusCode.BadRequest);
        Require(await RejectLoginAsync(http, email, password) == unknown);
        using (var changed = await http.PostAsJsonAsync("/api/auth/reset-password", body, _ct))
            Require(changed.StatusCode == HttpStatusCode.OK);
        using (var replay = await http.PostAsJsonAsync("/api/auth/reset-password", body, _ct))
            Require(replay.StatusCode == HttpStatusCode.BadRequest);

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", initial);
        using (var revoked = await http.GetAsync("/api/auth/api-key", _ct))
            Require(revoked.StatusCode == HttpStatusCode.Unauthorized);
        http.DefaultRequestHeaders.Authorization = null;
        Require(await RejectLoginAsync(http, email, password) == unknown);
        await LoginAsync(http, email, newer);
        database.Sql.Reset();
        database.Sql.CaptureNextSelect = true;
        await LoginAsync(http, email, newer);
        Require(database.Sql.Statements.Length == 1);
        await using var db = database.Open();
        await database.Sql.InspectPlanAsync("Credential", db, _ct);
        Require(await ReadKeyAsync(http) == key);
        Require((await AuthQueries.ResetRecipient(db, email.ToUpperInvariant(), _ct))?.Email == email);
        var admission = app.Services.GetRequiredService<AuthAdmission>();
        while (admission.TryEnter(IPAddress.Loopback)) admission.Exit();
        using var rejectedByLimit = await http.PostAsJsonAsync("/api/auth/login", new { email, password = newer }, _ct);
        Require(rejectedByLimit.StatusCode == HttpStatusCode.TooManyRequests);
        Require(await ReadKeyAsync(http) == key);
        Console.WriteLine("OK Identity concurrent registration, JWT invalidation, one-time reset, lockout, API key retained. Warm login 1 SQL.");
    }

    private async Task ProfileAsync(HttpClient client)
    {
        using (var rejected = await client.PutAsJsonAsync("/api/auth/user",
            new { firstName = "Forbidden", balance = 20 }, _ct))
            Require(rejected.StatusCode == HttpStatusCode.BadRequest);
        database.Sql.Reset();
        using var valid = await client.PutAsJsonAsync("/api/auth/user", new { firstName = "  Ada  ", lastName = "Q" }, _ct);
        Require(valid.StatusCode == HttpStatusCode.OK);
        Require(await FieldAsync(valid, "firstName") == "Ada");
        Require(database.Sql.Statements.Length == 2);
        Require(!database.Sql.Statements.Any(s => s.Contains("Balance") || s.Contains("PasswordHash")));
        using var partial = await client.PutAsJsonAsync("/api/auth/user", new { lastName = "R" }, _ct);
        Require(partial.StatusCode == HttpStatusCode.OK && await FieldAsync(partial, "firstName") == "Ada");
    }

    private async Task<string> RejectLoginAsync(HttpClient http, string email, string password)
    {
        using var response = await http.PostAsJsonAsync("/api/auth/login", new { email, password }, _ct);
        Require(response.StatusCode == HttpStatusCode.Unauthorized);
        return await FieldAsync(response, "error");
    }

    private async Task LoginAsync(HttpClient http, string email, string password)
    {
        http.DefaultRequestHeaders.Authorization = null;
        using var response = await http.PostAsJsonAsync("/api/auth/login", new { email, password }, _ct);
        Require(response.StatusCode == HttpStatusCode.OK);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await FieldAsync(response, "token"));
    }

    private async Task<string> ReadKeyAsync(HttpClient http)
    {
        using var response = await http.GetAsync("/api/keys", _ct);
        Require(response.StatusCode == HttpStatusCode.OK && response.Headers.CacheControl?.NoStore == true);
        using var listing = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(_ct));
        var entry = listing.RootElement.GetProperty("items")[0];
        Require(!entry.TryGetProperty("secret", out _) && !entry.TryGetProperty("key", out _));
        return entry.GetProperty("prefix").GetString()!;
    }

    private async Task<string> ForgotAsync(HttpClient http, string email)
    {
        using var response = await http.PostAsJsonAsync("/api/auth/forgot-password", new { email }, _ct);
        Require(response.StatusCode == HttpStatusCode.OK);
        return await FieldAsync(response, "message");
    }

    private async Task<string> FieldAsync(HttpResponseMessage response, string name)
    {
        var value = await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
        return Present(value.GetProperty(name).GetString());
    }
}
