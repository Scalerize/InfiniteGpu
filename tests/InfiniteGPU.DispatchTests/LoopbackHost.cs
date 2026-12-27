using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using FluentValidation;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Application;
using InfiniteGPU.Backend.Features.Artifacts.Domain;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Subtasks.Endpoints;
using InfiniteGPU.Backend.Features.Subtasks.Validators;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.DispatchTests;

/// <summary>Local integration tests with an isolated SQL Server LocalDB and synthetic identities only.</summary>
internal sealed class LoopbackHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    public static string UserHeader => "X-Dispatch-Test-User";
    public Uri BaseAddress { get; }
    public IServiceProvider Services => _app.Services;

    private LoopbackHost(WebApplication app)
    {
        _app = app;
        BaseAddress = new Uri(app.Urls.Single());
        if (!BaseAddress.IsLoopback) throw new InvalidOperationException("Tests require a loopback listener.");
    }

    public static async Task<LoopbackHost> StartAsync(DbContextOptions<AppDbContext> database,
        IConfiguration settings, CancellationToken ct,
        Action<IServiceCollection>? configure = null, Action<WebApplication>? map = null,
        IProviderArtifactVerifier? artifacts = null)
    {
        await using (var probe = new AppDbContext(database))
        {
            var connection = probe.Database.GetDbConnection();
            if (!connection.DataSource.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase) ||
                !connection.Database.Contains("Test", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Loopback integration tests require a dedicated LocalDB test catalog.");
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing", Args = [], ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddConfiguration(settings);
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddAuthentication(TestIdentity.NameOfScheme)
            .AddScheme<AuthenticationSchemeOptions, TestIdentity>(TestIdentity.NameOfScheme, _ => { });
        services.AddAuthorization();
        services.AddRateLimiter(_ => { });
        services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        services.AddValidatorsFromAssemblyContaining<CompleteSubtaskCommandValidator>();
        services.AddScoped(_ => new AppDbContext(database));
        services.AddScoped<IExecutionPlanService, ExecutionPlanService>();
        services.AddScoped<IDistributedTrainingService, DistributedTrainingService>();
        services.AddSignalR();
        services.AddDispatch(settings);
        services.AddSubtaskHandlers();
        configure?.Invoke(services);
        if (artifacts != null || !services.Any(s => s.ServiceType == typeof(TaskArtifactStorage)))
        {
            services.RemoveAll<IProviderArtifactVerifier>();
            services.AddSingleton<IProviderArtifactVerifier>(artifacts ?? new NoFiles());
        }
        var app = builder.Build();
        try
        {
            app.UseRouting();
            app.UseRateLimiter();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapProviderSubtaskEndpoints();
            app.MapHub<TaskHub>("/taskhub");
            map?.Invoke(app);
            await app.StartAsync(ct);
            return new LoopbackHost(app);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(); }
        finally { await _app.DisposeAsync(); }
    }

    // Transport-only hosts have no storage. The cluster hosts register the real verifier.
    private sealed class NoFiles : IProviderArtifactVerifier
    {
        public Task<bool> VerifyAsync(string owner, Guid lease, ProviderArtifact[] files, CancellationToken ct)
            => Task.FromResult(false);
    }

    // No password, JWT, external identity provider or real account is ever used in this process.
    private sealed class TestIdentity(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string NameOfScheme = "LoopbackTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var id = Request.Headers[UserHeader];
            if (Context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address) ||
                id.Count != 1 || string.IsNullOrWhiteSpace(id[0]) || id[0]!.Length > 450)
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id[0]!)], NameOfScheme);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), NameOfScheme);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
