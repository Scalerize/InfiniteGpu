using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Endpoints;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Language.Web;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Templates.Web;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.ClusterTests;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.DispatchTests;
using InfiniteGPU.TrainingTests.Integration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using User = InfiniteGPU.Backend.Data.Entities.ApplicationUser;

if (args is ["--memory-topology"])
{
    MemoryTopology.Verify();
    return;
}

bool tensor = args is ["--tensor-local", _, ..] &&
    args.Skip(2).All(a => a is "--direct" or "--personal" or "--mixed") &&
    args.Skip(2).Count(a => a == "--direct") <= 1 &&
    args.Skip(2).Count(a => a is "--personal" or "--mixed") <= 1;
if (!tensor && (args.Length < 3 || args[0] != "--online-hf"))
    throw new ArgumentException("Use --tensor-local <node> [--direct] [--personal | --mixed] or --online-hf <node> <cache> [--direct]");
var target = tensor && args.Contains("--personal") ? RunTarget.Personal :
    tensor && args.Contains("--mixed") ? RunTarget.Mixed : RunTarget.Network;
if (!File.Exists(args[1])) throw new FileNotFoundException("Missing native node executable.");
// Public Hub transfers dominate a cold integration run, especially with several independent providers.
var duration = int.TryParse(Environment.GetEnvironmentVariable("INFINITEGPU_CLUSTER_TEST_MINUTES"), out int minutes)
    && minutes > 0 ? minutes : 10;
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(duration));
var ct = limit.Token;
var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("TestHost/limits.json", optional: false).Build();
bool applications = args.Contains("--tool-apps");
bool tools = args.Contains("--tools") || applications;
var connection = new SqlConnectionStringBuilder
{
    DataSource = @"(localdb)\MSSQLLocalDB",
    InitialCatalog = (applications ? ToolSqlProbe.Prefix : "InfiniteGPU_ClusterTests_") + Guid.NewGuid().ToString("N"),
    IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 35, Pooling = true
};
// Only this isolated LocalDB catalog competes for memory with the native Qwen
// process on the same laptop. Keep the service's own lease and HTTP deadlines.
if (tools) connection.CommandTimeout = 90;
var options = new DbContextOptionsBuilder<AppDbContext>()
    .UseSqlServer(connection.ConnectionString, sql => sql.EnableRetryOnFailure()).Options;
await using var db = new AppDbContext(options);
if (await db.Database.CanConnectAsync(ct) || !await db.Database.EnsureCreatedAsync(ct))
    throw new InvalidOperationException("Integration tests require a new, isolated LocalDB catalog.");
try
{
    var providerIds = Enumerable.Range(1, 4).Select(i => $"local-provider-{i}").ToArray();
    const string requester = "local-requester";
    int sdkIndex = Array.IndexOf(args, "--openai-sdk");
    string? python = sdkIndex >= 0 && args.Length > sdkIndex + 1
        ? Path.GetFullPath(args[sdkIndex + 1]) : null;
    if (sdkIndex >= 0 && !File.Exists(python)) throw new ArgumentException("Supply the local SDK Python executable.");
    if (tools && (applications == (python != null) || args.Contains("--chat") || tensor))
        throw new ArgumentException("Use --online-hf <node> <cache> with --openai-sdk <python> --tools or --tool-apps.");
    var secret = "local-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
    var probe = applications ? new ToolSqlProbe(options, secret) : null;
    db.Users.AddRange(providerIds.Append(requester).Select(id => new User
    {
        Id = id, UserName = id, IsActive = true, Balance = 100
    }));
    if (python != null || applications)
        db.ApiKeys.Add(new InfiniteGPU.Backend.Data.Entities.ApiKey { UserId = requester, Key = secret, Prefix = secret[..16] });
    await db.SaveChangesAsync(ct);
    db.ChangeTracker.Clear();
    var storage = new LoopbackStorage();
    // On the direct path two of four ranks have no attention or adapter to download.
    int heads = args.Contains("--direct") ? 2 : 4;
    using var fixture = tensor ? new TensorClusterFixture(db, heads) : null;
    var identity = new LoopbackIdentity(duration + 1);
    await using var host = await LoopbackHost.StartAsync(options, settings, ct, services =>
    {
        probe?.Register(services);
        identity.Configure(services);
        services.AddLogging(logging => logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning)
            .AddFilter("InfiniteGPU.Backend.Features.Language", LogLevel.Information)
            .AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Error));
        services.AddIdentityCore<User>().AddEntityFrameworkStores<AppDbContext>();
        services.AddTaskHandlers();
        services.AddSingleton(_ => storage.CreateClient());
        services.AddScoped<ITaskUploadUrlService, TaskUploadUrlService>();
        services.AddSingleton<TaskArtifactStorage>();
        services.AddScoped<ITaskResourceEstimator, TaskResourceEstimator>();
        services.AddLanguage(settings);
        services.AddInference(settings);
        services.AddProgrammaticAccess(settings);
        services.AddOpenAiCompatibility(settings);
        if (fixture != null)
        {
            services.AddSingleton(_ => fixture.Open());
            FixtureTrainingQuotes.UseQuoteClock(services, fixture.QuoteClock);
        }
    }, app =>
    {
        app.UseCors();
        app.UseWebSockets();
        app.MapLanguageEndpoints();
        app.MapOpenAiCompatibility();
        app.MapTaskEndpoints();
        app.MapProgrammaticAccess();
        storage.Map(app);
    });
    await using var scenario = new ClusterScenario(host.BaseAddress, identity, args[1], fixture?.Cache ?? args[2],
        args.Contains("--direct"), ct, fixture, target, probe);
    await scenario.RunAsync(requester, providerIds, args.Contains("--dataset-only"), args.Contains("--bad-digest"),
        args.Contains("--batch"), python, secret, args.Contains("--chat"),
        args.Contains("--gpu") || args.Contains("--tight-gpu"), args.Contains("--tight-gpu"), args.Contains("--late"),
        args.Contains("--paged"), args.Contains("--phases"), tools);
    if (tensor)
    {
        // Exports verify every file including its header. Restores read only the signed
        // layers from each owner. Feed-forward-only ranks never read an adapter.
        const long dataBytes = 2L * 4 * (64 + 64 + 64 + 32) * sizeof(float);
        if (storage.WholeBytes != fixture!.ExportBytes || storage.RangeBytes != dataBytes * fixture.RestoredCopies ||
            storage.Count != fixture.Checkpoints || storage.Count != 7)
            throw new InvalidDataException($"Adapter reads: {storage.WholeBytes} whole, {storage.RangeBytes} ranges.");
        Console.WriteLine($"PASS {storage.RangeBytes} adapter bytes, {4 - heads} ranks without adapter reads.");
        Console.WriteLine($"PASS offline decoder and LoRA via {target}, verified grants and restored checkpoints.");
    }
    else if (args.Skip(3).All(a => a == "--direct"))
    {
        // Re-cut the same 30-layer SmolLM2 adapter 3 → 4 for training and 4 → 2 for
        // inference. Every logical factor is read exactly once on each resume.
        const long dataBytes = 30L * 4 * (576 + 576 + 576 + 192) * sizeof(float);
        if (storage.WholeBytes != 0 || storage.RangeBytes != dataBytes * 2)
            throw new InvalidDataException($"Adapter reads: {storage.WholeBytes} whole, {storage.RangeBytes} ranges.");
        Console.WriteLine($"PASS 2 repartitions, {storage.RangeBytes} adapter bytes, no unassigned factors.");
    }
    if (python != null || applications)
        await SdkLedger.VerifyAsync(db, requester, applications ? 4 : tools ? 3 : args.Contains("--chat") ? 4 : 2,
        ct, tools ? 1 : 3);
    probe?.VerifyLogs();
    InfiniteGPU.TestHost.ComputeLeaseProbe.Report();
    Console.WriteLine($"PASS worker protocol V{HardwareCapabilitiesDto.ProfileProtocol}, profiled registration.");
    Console.WriteLine($"PASS cluster HTTP, JWT, SignalR, native participants. {storage.Count} isolated artifacts.");
}
finally
{
    var active = db.Database.GetDbConnection();
    if (active.DataSource != connection.DataSource || active.Database != connection.InitialCatalog)
        throw new InvalidOperationException("Unexpected test catalog.");
    if (!await db.Database.EnsureDeletedAsync())
        throw new InvalidOperationException("Failed to remove the test catalog.");
}
