using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Acquisition;
using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.ExecutionTests;

internal static class AcquisitionScenarios
{
    private sealed class MockGoogle : HttpMessageHandler, IHttpClientFactory
    {
        internal List<string> Transactions { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsoluteUri == "https://oauth2.googleapis.com/token")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "test" }) };
            Require(request.RequestUri?.AbsoluteUri == "https://datamanager.googleapis.com/v1/events:ingest");
            Require(request.Headers.Authorization?.ToString() == "Bearer test");
            var body = await Present(request.Content).ReadFromJsonAsync<JsonElement>(ct);
            var conversion = body.GetProperty("events")[0];
            Require(conversion.GetProperty("eventSource").GetString() == "APP");
            Transactions.Add(Present(conversion.GetProperty("transactionId").GetString()));
            return new(Transactions.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        }
    }

    internal static async Task RunAsync(TestDatabase database)
    {
        const string origin = "https://landing.test";
        var ct = database.Token;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Configuration["Frontend:NetworkStatsOrigins:0"] = origin;
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => database.Open());
        builder.Services.AddIdentity<Entity.ApplicationUser, IdentityRole>().AddEntityFrameworkStores<AppDbContext>();
        builder.Services.ConfigureApplicationCookie(o =>
        {
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
        });
        builder.Services.AddScoped<AuthStore>();
        builder.Services.AddScoped<RegistrationCodes>();
        builder.Services.AddSingleton<UnknownAccountCheck>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddAuthorization();
        builder.Services.AddAcquisition(builder.Configuration);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseCors();
        app.UseRateLimiter();
        app.UseAuthentication();
        string? principal = null;
        app.Use(async (context, next) =>
        {
            if (principal is not null)
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, principal)], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapAcquisition();
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/api/acquisition/") };
        async Task Post(string path, object data, HttpStatusCode expected = HttpStatusCode.NoContent)
        {
            using var response = await client.PostAsJsonAsync(path, data, ct);
            Require(response.StatusCode == expected, $"{path} returned {response.StatusCode} instead of {expected}");
        }
        async Task<string> Register(string? code)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var userName = Guid.NewGuid().ToString("N");
            var request = new RegisterCommand(userName, userName + "@fixtures.scalerize.fr", "OnlyForTests1!", false, code);
            var codes = scope.ServiceProvider.GetRequiredService<RegistrationCodes>();
            var ticket = Present(await codes.ReserveAsync(request, ct));
            var proof = new ConfirmRegistration(request, ticket.Id, ticket.Code);
            return Present(await scope.ServiceProvider.GetRequiredService<AuthStore>().RegisterAsync(proof, ct)).Id;
        }
        await using var db = database.Open();
        var sessions = db.AcquisitionSessions.AsNoTracking();
        var events = db.AcquisitionEvents.AsNoTracking();
        var touches = db.AcquisitionTouchpoints.AsNoTracking();
        var browser = Guid.NewGuid().ToString("N");
        var code = Guid.NewGuid().ToString("N");
        var visit = new { browser, consent = true, page = "/providers.html",
            parameters = new { campaignid = "800", creative = "900", gclid = "clickA", email = "ignored" } };
        client.DefaultRequestHeaders.Add("Origin", "https://foreign.test");
        await Post("visit", visit, HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", origin);
        await Post("visit", visit with { consent = false }, HttpStatusCode.BadRequest);
        await Register(null);
        await Register("malformed");
        Require(!await sessions.AnyAsync(ct));
        await Post("visit", visit);
        await Post("visit", visit with { parameters = visit.parameters with { creative = "901", gclid = "clickB" } });
        Require(await touches.CountAsync(ct) == 2 && !await touches.AnyAsync(t => t.Parameters.Contains("ignored"), ct));
        await Post("download", new { browser, code });
        client.DefaultRequestHeaders.Remove("Origin");
        await Post("launch", new { code });
        await Post("launch", new { code });
        var user = await Register(code);
        await Register(code);
        var session = await sessions.SingleAsync(ct);
        Require(session.UserId == user && session.CodeHash is null && session.CodeUntil is null);
        Require(await events.CountAsync(ct) == 3);
        await Post("visit", visit, HttpStatusCode.Conflict);
        await Post("sharing", new { }, HttpStatusCode.Unauthorized);
        principal = user;
        await Post("sharing", new { });
        await Post("sharing", new { });
        db.Devices.Add(new Entity.Device { ProviderUserId = user, DeviceIdentifier = "test", LastConnectedAtUtc = DateTime.UtcNow });
        db.Tasks.Add(new Entity.Task { UserId = user, Status = TaskState.Failed, CompletedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(ct);
        await AcquisitionWorker.ReconcileAsync(db, DateTime.UtcNow, ct);
        Require(await events.CountAsync(ct) == 5);
        var job = new Entity.Task { UserId = user, Status = TaskState.Completed, CompletedAt = DateTime.UtcNow };
        var work = new Subtask { TaskId = job.Id, AssignedProviderId = user, Status = SubtaskStatus.Completed, CompletedAt = DateTime.UtcNow };
        db.Tasks.Add(job);
        db.Subtasks.Add(work);
        db.Earnings.Add(new Entity.Earning { ProviderUserId = user, TaskId = job.Id, SubtaskId = work.Id, Amount = 0.1m });
        db.Settlements.Add(new Entity.Settlement { UserId = user, Status = Entity.SettlementStatus.Completed, Amount = 0.1m,
            CompletedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(ct);
        await AcquisitionWorker.ReconcileAsync(db, DateTime.UtcNow, ct);
        await AcquisitionWorker.ReconcileAsync(db, DateTime.UtcNow, ct);
        var expected = new[] { "completed", "connected", "download", "earned", "launch", "payout", "requested", "sharing", "signup" };
        Require((await events.OrderBy(e => e.Name).Select(e => e.Name).ToListAsync(ct)).SequenceEqual(expected));
        var signup = await events.SingleAsync(e => e.Name == "signup", ct);
        var history = await touches.OrderByDescending(t => t.Id).Select(t => t.Parameters).ToListAsync(ct);
        var json = JsonSerializer.SerializeToElement(AcquisitionWorker.Payload("1234567890", "1", signup, history));
        var conversion = json.GetProperty("events")[0];
        Require(conversion.GetProperty("adIdentifiers").GetProperty("gclid").GetString() == "clickB");
        Require(conversion.GetProperty("transactionId").GetString() == signup.Id.ToString("N"));
        Require(json.GetProperty("consent").GetProperty("adPersonalization").GetString() == "CONSENT_DENIED");
        Require(!json.ToString().Contains(user) && !json.ToString().Contains("creative"));
        Require(AcquisitionWorker.Payload("1234567890", "1", signup, ["{}"]) is null);
        // Simulate transient rejection, retry and acknowledgement. No live credentials or network calls.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Acquisition:Google:CustomerId"] = "1234567890",
            ["Acquisition:Google:Actions:signup"] = "1",
            ["Acquisition:Google:ClientId"] = "test",
            ["Acquisition:Google:ClientSecret"] = "test",
            ["Acquisition:Google:RefreshToken"] = "test"
        }).Build();
        using var google = new MockGoogle();
        using var worker = new AcquisitionWorker(app.Services.GetRequiredService<IServiceScopeFactory>(),
            google, config, NullLogger<AcquisitionWorker>.Instance);
        await touches.ExecuteUpdateAsync(set => set.SetProperty(t => t.ArrivedUtc, DateTime.UtcNow.AddMinutes(-20)), ct);
        var pending = events.Where(e => e.Name == "signup");
        await pending.ExecuteUpdateAsync(set => set.SetProperty(e => e.OccurredUtc, DateTime.UtcNow.AddMinutes(-10)), ct);
        await worker.DeliverAsync(db, ct);
        await worker.DeliverAsync(db, ct);
        Require(google.Transactions.Count == 1 && (await pending.SingleAsync(ct)).SubmittedUtc is null);
        await pending.ExecuteUpdateAsync(set => set.SetProperty(e => e.RetryUtc, DateTime.UtcNow.AddMinutes(-1)), ct);
        await worker.DeliverAsync(db, ct);
        await worker.DeliverAsync(db, ct);
        Require(google.Transactions.Count == 2 && google.Transactions.Distinct().Single() == signup.Id.ToString("N"));
        Require((await pending.SingleAsync(ct)).SubmittedUtc is not null);
        Require((await client.DeleteAsync("me", ct)).StatusCode == HttpStatusCode.NoContent);
        Require(!await sessions.AnyAsync(ct) && !await touches.AnyAsync(ct) && !await events.AnyAsync(ct));
        principal = null;
        await Post("visit", visit);
        await Post("forget", new { browser });
        Require(!await sessions.AnyAsync(ct));
        await Post("visit", visit);
        await Post("download", new { browser, code });
        await AcquisitionWorker.ReconcileAsync(db, DateTime.UtcNow.AddDays(2), ct);
        await Register(code);
        Require((await sessions.SingleAsync(ct)).UserId is null);
        await AcquisitionWorker.ReconcileAsync(db, DateTime.UtcNow.AddDays(91), ct);
        Require(!await sessions.AnyAsync(ct) && !await touches.AnyAsync(ct) && !await events.AnyAsync(ct));
        Console.WriteLine("PASS attribution, real registration, one-use codes, Google payload, revocation and expiry.");
    }
}
