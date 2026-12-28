using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Endpoints;
using InfiniteGPU.Backend.Features.Language.Web;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Templates.Web;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.DispatchTests;
using InfiniteGPU.TrainingTests.Integration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = limit.Token;
var limits = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json").Build();
var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
    .AddInMemoryCollection(new[] { "Pricing", "TaskLimits", "Language", "Inference" }
        .SelectMany(section => limits.GetRequiredSection(section).AsEnumerable()))
    .AddJsonFile("TestHost/appsettings.json", optional: false).Build();
settings["Dispatch:BatchSize"] = limits["Dispatch:BatchSize"];
var connection = new SqlConnectionStringBuilder
{
    DataSource = @"(localdb)\MSSQLLocalDB", InitialCatalog = $"InfiniteGPU_TrainingTests_{Guid.NewGuid():N}",
    IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 35, Pooling = true
};
var options = new DbContextOptionsBuilder<AppDbContext>()
    .UseSqlServer(connection.ConnectionString, sql => sql.EnableRetryOnFailure()).Options;
await using var db = new AppDbContext(options);
if (await db.Database.CanConnectAsync(token) || !await db.Database.EnsureCreatedAsync(token))
    throw new InvalidOperationException("Integration tests require a new, isolated LocalDB catalog.");
try
{
    var providerIds = Enumerable.Range(1, 2).Select(i => $"test-provider-{i}").ToArray();
    const string requester = "test-requester";
    db.Users.AddRange(providerIds.Append(requester).Select(id => new ApplicationUser
    {
        Id = id, UserName = id, IsActive = true, Balance = 100
    }));
    await db.SaveChangesAsync(token);
    db.ChangeTracker.Clear();

    var storage = new LoopbackStorage();
    var identity = new LoopbackIdentity();
    await using var host = await LoopbackHost.StartAsync(options, settings, token, services =>
    {
        identity.Configure(services);
        services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<AppDbContext>();
        services.AddTaskHandlers();
        services.AddLanguage(settings);
        services.AddInference(settings);
        services.AddProgrammaticAccess(settings);
        services.AddSingleton(_ => storage.CreateClient());
        services.AddScoped<ITaskUploadUrlService, TaskUploadUrlService>();
        services.AddSingleton<TaskArtifactStorage>();
        services.AddScoped<ITaskResourceEstimator, TaskResourceEstimator>();
    }, app =>
    {
        app.MapTaskEndpoints();
        app.MapProgrammaticAccess();
        storage.Map(app);
    });
    var scenario = new TrainingScenario(host.BaseAddress, identity, token);
    await scenario.RunAsync(requester, providerIds);
    InfiniteGPU.TestHost.ComputeLeaseProbe.Report();
    Console.WriteLine($"PASS training over JWT HTTP + SignalR with isolated LocalDB and {storage.Count} in-memory artifacts.");
}
finally
{
    var active = db.Database.GetDbConnection();
    if (active.DataSource != connection.DataSource || active.Database != connection.InitialCatalog)
        throw new InvalidOperationException("Unexpected test catalog.");
    if (!await db.Database.EnsureDeletedAsync())
        throw new InvalidOperationException("Failed to remove the test catalog.");
}
