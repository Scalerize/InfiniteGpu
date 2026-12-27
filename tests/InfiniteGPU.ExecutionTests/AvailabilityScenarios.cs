using System.Net;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Availability;
using InfiniteGPU.Backend.Features.Availability.Infrastructure;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.ExecutionTests;

internal static class AvailabilityScenarios
{
    private sealed class Ingress : IIngressReadiness
    {
        public bool IsVerified { get; set; }
    }

    internal static async Task RunAsync(TestDatabase database)
    {
        // LocalDB does not exercise the authentication provider used by App Service.
        const SqlAuthenticationMethod method = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
        Require(SqlAuthenticationProvider.GetProvider(method)?.IsSupported(method) == true);

        var ct = database.Token;
        var ingress = new Ingress();
        bool fault = false;
        int connections = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddConfiguration(database.Settings);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IIngressReadiness>(ingress);
        builder.Services.AddSingleton<TimeProvider>(database.Clock);
        builder.Services.AddScoped(_ =>
        {
            Interlocked.Increment(ref connections);
            if (fault) throw new InvalidOperationException("Internal storage failure");
            return database.Open();
        });
        builder.Services.AddAvailability();
        await using var app = builder.Build();
        app.MapAvailability();
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        async Task ProbeAsync(string path, HttpStatusCode expected, bool head = false)
        {
            using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, path);
            using var response = await client.SendAsync(request, ct);
            Require(response.StatusCode == expected && response.Headers.CacheControl?.NoStore == true);
            CheckProtocol("Tensor", HardwareCapabilitiesDto.TensorProtocol);
            CheckProtocol("Pipeline", HardwareCapabilitiesDto.ComponentProtocol);
            CheckProtocol("Tensor-Training", HardwareCapabilitiesDto.TensorTrainingProtocol);
            CheckProtocol("Capture", HardwareCapabilitiesDto.CaptureProtocol);
            CheckProtocol("Kernel", HardwareCapabilitiesDto.KernelProtocol);
            void CheckProtocol(string name, int version)
            {
                string header = $"X-InfiniteGPU-{name}-Protocol";
                if (expected == HttpStatusCode.NoContent)
                    Require(response.Headers.GetValues(header).Single() ==
                        version.ToString(System.Globalization.CultureInfo.InvariantCulture));
                else Require(!response.Headers.Contains(header));
            }
            if (response.Headers.TryGetValues("X-InfiniteGPU-Build", out var releases))
            {
                string release = releases.Single();
                Require(expected == HttpStatusCode.NoContent && release.Length == 12 && release.All(char.IsAsciiHexDigit));
            }
            string body = await response.Content.ReadAsStringAsync(ct);
            Require(body == (expected == HttpStatusCode.OK && !head ? "InfiniteGPU" : ""));
        }

        const string ready = "/health/ready";
        database.Sql.Reset();
        await ProbeAsync("/", HttpStatusCode.OK);
        await ProbeAsync("/health/live", HttpStatusCode.OK, head: true);
        await ProbeAsync(ready, HttpStatusCode.ServiceUnavailable);
        Require(connections == 0 && database.Sql.Statements.Length == 0);

        ingress.IsVerified = true;
        await using var db = database.Open();
        const string provider = "probe-provider";
        db.Users.Add(new Entity.ApplicationUser { Id = provider, UserName = provider });
        int rows = 0;
        foreach (int total in new[] { 0, 1, 1024 })
        {
            for (; rows < total; rows++)
                db.Devices.Add(new Entity.Device { ProviderUserId = provider, DeviceIdentifier = $"device-{rows}" });
            await db.SaveChangesAsync(ct);
            database.Clock.Advance(21);
            int before = connections;
            database.Sql.Reset();
            await Task.WhenAll(Enumerable.Range(0, 48)
                .Select(i => ProbeAsync(ready, HttpStatusCode.NoContent, i % 2 == 0)));
            Require(connections == before + 1);
            string sql = database.Sql.Statements.Single();
            foreach (string column in new[] { "LanguageMemoryBytes", "SubmissionSha256", "ReleasedAtUtc", "ReservedAtUtc",
                "PipelineRuntime", "PricingJson", "ReplacedById", "RequestTemplates", "TemplateVersions",
                "TemplateUploads", "TaskItems", "Prefix" })
                Require(sql.Contains(column, StringComparison.Ordinal));
            Require(sql.Contains("TOP(0)", StringComparison.Ordinal) || sql.Contains("TOP (0)", StringComparison.Ordinal));
            Console.WriteLine($"PASS readiness, {total} devices, 48 concurrent probes, single TOP (0) SQL command.");
        }

        ingress.IsVerified = false;
        await ProbeAsync(ready, HttpStatusCode.ServiceUnavailable);
        ingress.IsVerified = true;
        int previous = connections;
        database.Clock.Advance(20);
        fault = true;
        await ProbeAsync(ready, HttpStatusCode.ServiceUnavailable);
        fault = false;
        await ProbeAsync(ready, HttpStatusCode.ServiceUnavailable);
        Require(connections == previous + 1);
        database.Clock.Advance(5);
        var probe = app.Services.GetRequiredService<Readiness>();
        await ThrowsAsync<OperationCanceledException>(() => probe.IsReadyAsync(new CancellationToken(true)));
        await ProbeAsync(ready, HttpStatusCode.NoContent);
        Require(connections == previous + 2);
        await app.StopAsync(ct);
        Require(!await probe.IsReadyAsync(ct));
        Console.WriteLine("PASS liveness without SQL, ingress gate, short failure cache, recovery, cancellation and shutdown.");
    }
}
