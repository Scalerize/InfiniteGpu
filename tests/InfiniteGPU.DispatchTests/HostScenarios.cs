using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using InfiniteGPU.Backend;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Finance.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string Browser = "https://ui.example.invalid";
    private const string Metrics = "https://metrics.example.invalid";
    private const string Untrusted = "https://ui.example.invalid.attacker.invalid";
    private const string ApplicationKey = "pk-synthetic-checkout-test";
    private const string InitialStamp = "synthetic-security-stamp";
    private const string TopUp = "/api/finance/topup";
    private const string Payout = "/api/finance/settlement";

    public async Task RunHostAsync()
    {
        await SeedAsync();
        var gateway = new FakeGateway();
        await using var db = database.Open();
        await SeedFinanceAsync(db, gateway);
        gateway.Accounts["acct_provider"] = new ConnectedAccount("acct_provider", true, false, "usd");
        Require(await db.Users.Where(u => u.Id == Seller).ExecuteUpdateAsync(setters =>
            setters.SetProperty(u => u.StripeConnectedAccountId, "acct_provider"), _ct) == 1);
        await db.Users.ExecuteUpdateAsync(setters => setters.SetProperty(u => u.SecurityStamp, InitialStamp), _ct);
        db.ApiKeys.Add(new Entity.ApiKey { Key = ApplicationKey, Prefix = ApplicationKey[..16], UserId = Buyer });
        await SaveAsync(db);

        ValidateOrigins();
        await CheckPricingSettingsAsync(gateway);
        await using (var untrusted = await StartHostAsync(gateway, false))
        {
            using var client = HostClient(untrusted);
            Require(untrusted.Services.GetRequiredService<IIngressReadiness>().IsVerified);
            await ProxyChecksAsync(client, trusted: false);
            await untrusted.StopAsync(_ct);
        }

        await AppServiceChecksAsync(gateway);
        await using var app = await StartHostAsync(gateway, true);
        try
        {
            using var http = HostClient(app);
            Require(app.Services.GetRequiredService<IIngressReadiness>().IsVerified);
            await ProxyChecksAsync(http, trusted: true);
            await BrowserChecksAsync(app, http);
            await HostCheckoutAsync(app, http, gateway);
            await SessionChecksAsync(app, http);
            await HostDispatchAsync(app);
        }
        finally { await app.StopAsync(CancellationToken.None); }
        Console.WriteLine("All full host scenarios passed.");
    }

    private async Task CheckPricingSettingsAsync(FakeGateway gateway)
    {
        foreach (var (setting, invalid) in new[]
        {
            ("GpuMultiplier", "0"), ("CustomerFactor", "1.1"),
            ("Quotes:LifetimeMinutes", "61"), ("Quotes:Capacity", "0")
        })
        {
            try
            {
                await using var unexpected = await StartHostAsync(gateway, false,
                    configure: cfg => cfg["Pricing:" + setting] = invalid);
                throw new InvalidOperationException($"Unexpected startup with Pricing:{setting} outside limits.");
            }
            catch (OptionsValidationException e) when (e.OptionsType.Name is "RateCard" or "QuoteSettings") { }
        }
        await using var app = await StartHostAsync(gateway, false, configure: cfg =>
        {
            cfg["Pricing:Version"] = "custom-settings";
            cfg["Pricing:GlobalMultiplier"] = "2";
            cfg["Pricing:CpuMultiplier"] = "0.5";
            cfg["Pricing:OutputMultiplier"] = "0.25";
        });
        using var http = HostClient(app);
        await ReadyAsync(http, true);
        var prices = await http.GetFromJsonAsync<Dictionary<string, string>>("/api/pricing", _ct);
        Require(prices is not null && prices["version"] == "custom-settings"
            && prices["inputPerMillion"] == "0.0855" && prices["outputPerMillion"] == "0.127125"
            && prices["cpuPerThousand"] == "0.1005" && prices["gpuPerThousand"] == "0.35");
        await app.StopAsync(_ct);
        Console.WriteLine("PASS pricing overrides, public rate card, schema readiness and invalid startup settings.");
    }

    private async Task<WebApplication> StartHostAsync(FakeGateway gateway, bool proxy, ProbeRig? ingress = null,
        Action<IConfiguration>? configure = null, Action<IServiceCollection>? replace = null)
    {
        await using var db = database.Open();
        var connection = db.Database.GetDbConnection();
        Require(connection.DataSource == @"(localdb)\MSSQLLocalDB" &&
            connection.Database.StartsWith("InfiniteGPU.DispatchTests.", StringComparison.Ordinal));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing", ContentRootPath = AppContext.BaseDirectory, Args = [],
            ApplicationName = typeof(InfiniteGpuHost).Assembly.FullName
        });
        builder.Configuration.Sources.Clear();
        // A chained configuration provider also forwards writes. Each host must have
        // its own environment, especially when testing automatic and manual proxies.
        builder.Configuration.AddInMemoryCollection(database.Settings.AsEnumerable().Where(p => p.Value is not null));
        builder.Configuration.AddJsonFile("TestHost/host.json", optional: false, reloadOnChange: false);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connection.ConnectionString,
            ["Jwt:Key"] = RandomNumberGenerator.GetHexString(64), ["AzureStorage:ConnectionString"] = "UseDevelopmentStorage=true",
            ["Stripe:SecretKey"] = "mock", ["Stripe:WebhookSecret"] = FakeNotification.Platform,
            ["Stripe:ConnectWebhookSecret"] = FakeNotification.Connected, ["Auth:AttemptsPerMinute"] = "2",
            ["Finance:ConcurrentRequests"] = "2", ["Finance:WritesPerMinute"] = "16",
            ["Dispatch:SweepSeconds"] = "2", ["Dispatch:LeaseSeconds"] = "60"
        });
        if (proxy) builder.Configuration["Proxy:KnownProxies:0"] = "127.0.0.1";
        ingress?.Configure(builder.Configuration);
        configure?.Invoke(builder.Configuration);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, 0);
            if (ingress != null) server.Listen(IPAddress.IPv6Loopback, 0);
        });
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });

        InfiniteGpuHost.Register(builder);
        var services = builder.Services;
        ingress?.ReplaceTransport(services);
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(database.Sql));
        services.RemoveAll<IFinanceGateway>();
        services.AddSingleton<IFinanceGateway>(gateway);
        services.RemoveAll<IEmailSender>();
        services.AddSingleton<IEmailSender>(new Mailbox());
        replace?.Invoke(services);
        var app = builder.Build();
        try
        {
            InfiniteGpuHost.Map(app);
            ingress?.InspectRequests(app);
            await using var scope = app.Services.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var actual = provider.GetRequiredService<AppDbContext>().Database.GetDbConnection();
            Require(actual.DataSource == connection.DataSource && actual.Database == connection.Database);
            Require(ReferenceEquals(gateway, provider.GetRequiredService<IFinanceGateway>()));
            Require(provider.GetRequiredService<IEmailSender>() is Mailbox);
            await app.StartAsync(_ct);
            Require(app.Urls.All(value => new Uri(value).IsLoopback));
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static HttpClient HostClient(WebApplication app)
    {
        var address = new Uri(app.Urls.Single());
        Require(address.IsLoopback);
        return new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(30)
        };
    }

    private static string Jwt(WebApplication app, string id, string stamp = InitialStamp) =>
        app.Services.GetRequiredService<JwtService>().GenerateJwtToken(id, id, null, stamp);

    private Task<HttpResponseMessage> HostRequestAsync(HttpClient client, string path, string? bearer,
        object? body = null, string? origin = null)
    {
        var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body != null) request.Content = JsonContent.Create(body);
        if (origin != null) request.Headers.Add("Origin", origin);
        return SendAsync();

        async Task<HttpResponseMessage> SendAsync()
        {
            using (request) return await client.SendAsync(request, _ct);
        }
    }

    private static void ValidateOrigins()
    {
        foreach (var value in new[] { "*", "https://user@example.com", Browser + "/bad", "http://example.com", "null" })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Frontend:AllowedOrigins:0"] = value }).Build();
            try { IncomingRequests.Register(new ServiceCollection(), configuration); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Accepted an invalid browser origin.");
        }
        foreach (var value in new[] { "*", "0.0.0.0", "127.1", "1", "::", "::ffff:0.0.0.0", "10.0.0.0/8", "example.com" })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["Frontend:AllowedOrigins:0"] = Browser, ["Proxy:KnownProxies:0"] = value }).Build();
            try { IncomingRequests.Register(new ServiceCollection(), configuration); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("Accepted an invalid proxy.");
        }
    }

    private async Task ProxyChecksAsync(HttpClient http, bool trusted)
    {
        async Task<HttpStatusCode> RejectAsync(string forwarded)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { email = "invalid", password = "" })
            };
            request.Headers.Add("X-Forwarded-For", forwarded);
            using var result = await http.SendAsync(request, _ct);
            return result.StatusCode;
        }
        Require(await RejectAsync("192.0.2.1, 203.0.113.1") == HttpStatusCode.Unauthorized);
        Require(await RejectAsync("192.0.2.2, 203.0.113.1") == HttpStatusCode.Unauthorized);
        Require(await RejectAsync("192.0.2.3, 203.0.113.1") == HttpStatusCode.TooManyRequests);
        Require(await RejectAsync("192.0.2.1, 203.0.113.2") ==
            (trusted ? HttpStatusCode.Unauthorized : HttpStatusCode.TooManyRequests));
        Console.WriteLine($"PASS trusted proxy {trusted}, one accepted hop, untrusted forwarded addresses cannot evade login limits.");
    }
}
