using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Auth;
using InfiniteGPU.Backend.Features.Auth.Endpoints;
using InfiniteGPU.Backend.Features.Finance;
using InfiniteGPU.Backend.Features.Finance.Endpoints;
using InfiniteGPU.Backend.Features.Inference.Endpoints;
using InfiniteGPU.Backend.Features.Language.Web;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Backend.Features.Templates.Web;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.DispatchTests;
using InfiniteGPU.OnnxClusterTests;
using InfiniteGPU.TrainingTests.Integration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using User = InfiniteGPU.Backend.Data.Entities.ApplicationUser;

// The online variant includes a verified Hub transfer. Offline runs keep the existing three-minute deadline.
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(args.Contains("--external-minilm") || args.Contains("--pinned-minilm") ? 50 : args.Contains("--import-minilm") || args is ["--provider"] ? 15 : 3));
var ct = limit.Token;
if (args is ["--provider"]) return await ProviderProcess.RunAsync(ct);
if (args is not ["--azurite", var script, "--fixtures", var fixtures, ..] ||
    args.Skip(4).Any(flag => flag is not ("--tiny" or "--minilm" or "--import-minilm" or "--external-minilm" or "--pinned-minilm" or "--projection" or "--check-ui" or "--template-api" or "--personal" or "--studio-mixed" or "--queued")) ||
    args.Contains("--queued") && !args.Contains("--projection") && !args.Contains("--studio-mixed") ||
    args.Count(flag => flag is "--personal" or "--template-api" or "--studio-mixed") > 1)
    throw new ArgumentException("Expected --azurite <blob/main.js> --fixtures <offline ONNX directory> [--tiny | --minilm | --import-minilm | --external-minilm | --pinned-minilm | --projection] [--check-ui] [--template-api | --personal | --studio-mixed] [--queued].");

var personal = args.Contains("--personal");
var mixed = args.Contains("--studio-mixed");
var model = mixed || args.Contains("--projection") ? ModelCase.Projection() :
    args.Contains("--pinned-minilm") ? (await ModelCase.ExternalMiniLmAsync(fixtures, ct)) with { Name = "PinnedMiniLM" } :
    args.Contains("--external-minilm") ? await ModelCase.ExternalMiniLmAsync(fixtures, ct) :
    args.Contains("--import-minilm") || args.Contains("--minilm") ? ModelCase.MiniLm(fixtures) :
    args.Contains("--tiny") ? ModelCase.TinyStories(fixtures) : ModelCase.Bert(fixtures);
// Reuse only the rate card, engine settings and task limits. Never import deployment credentials or URLs.
var backend = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json").Build();
var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
    .AddInMemoryCollection(new[] { "Pricing", "Inference", "Language", "TaskLimits" }
        .SelectMany(section => backend.GetRequiredSection(section).AsEnumerable()))
    .AddJsonFile("TestHost/appsettings.json", optional: false).Build();
// The language service validates its worker limit against the dispatch batch at startup.
settings["Dispatch:BatchSize"] = backend["Dispatch:BatchSize"];
var rates = settings.GetRequiredSection("Pricing").Get<RateCard>() ?? throw new InvalidDataException("Pricing");
var connection = new SqlConnectionStringBuilder
{
    DataSource = @"(localdb)\MSSQLLocalDB", InitialCatalog = $"InfiniteGPU_OnnxTests_{Guid.NewGuid():N}",
    IntegratedSecurity = true, TrustServerCertificate = true, ConnectTimeout = 35, Pooling = true
};
var options = new DbContextOptionsBuilder<AppDbContext>()
    .UseSqlServer(connection.ConnectionString, sql => sql.EnableRetryOnFailure()).Options;
await using var db = new AppDbContext(options);
if (await db.Database.CanConnectAsync(ct) || !await db.Database.EnsureCreatedAsync(ct))
    throw new InvalidOperationException("Expected a new isolated LocalDB catalog.");
try
{
    const string requester = "onnx-requester";
    var users = Enumerable.Range(1, 3).Select(i => $"onnx-provider-{i}").ToArray();
    db.Users.AddRange(users.Append(requester).Select(id => new User
    {
        Id = id, UserName = id, IsActive = true, Balance = personal && id == requester ? 0m : Requester.OpeningBalance
    }));
    await db.SaveChangesAsync(ct);
    db.ChangeTracker.Clear();

    await using var storage = await LocalStorage.StartAsync(script, ct);
    var identity = new LoopbackIdentity(lifetimeMinutes: args.Contains("--import-minilm") || model.Pinned ? 16 : 4);
    var download = new FirstDownload();
    var timings = new LeaseTimings();
    await using var host = await LoopbackHost.StartAsync(options, settings, ct, services =>
    {
        identity.Configure(services);
        services.AddSignalR(options => options.AddFilter(timings));
        services.AddIdentityCore<User>().AddEntityFrameworkStores<AppDbContext>();
        services.AddOptions<FrontendOptions>().BindConfiguration("Frontend");
        services.AddAuthHandlers();
        services.Configure<ServiceKeyOptions>(keys => keys.MasterSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        services.AddTaskHandlers();
        services.AddSingleton(_ => storage.CreateClient());
        services.AddScoped<ITaskUploadUrlService, TaskUploadUrlService>();
        services.AddSingleton<TaskArtifactStorage>();
        services.AddScoped<ITaskResourceEstimator, TaskResourceEstimator>();
        services.AddOptions<RateCard>().BindConfiguration("Pricing").Validate(card => card.Valid()).ValidateOnStart();
        services.AddLanguage(settings);
        services.AddInference(settings);
        services.AddProgrammaticAccess(settings);
        services.AddOpenAiCompatibility(settings);
        services.AddFinance(settings);
    }, app =>
    {
        app.UseCors();
        app.Use(download.HoldAsync);
        app.MapAuthEndpoints();
        app.MapTaskEndpoints();
        app.MapLanguageEndpoints();
        app.MapProgrammaticAccess();
        app.MapFinanceEndpoints();
    });

    var providers = new List<ProviderProcess>();
    try
    {
        bool Local(string user) => personal || mixed && user == users[0];
        var workerTokens = users.Select(user => Local(user) ? requester : user).Distinct()
            .ToDictionary(user => user, user => identity.Issue(user), StringComparer.Ordinal);
        async Task StartProvidersAsync()
        {
            foreach (var user in users)
                providers.Add(await ProviderProcess.StartAsync(host.BaseAddress, storage.Port, user,
                    workerTokens[Local(user) ? requester : user], Local(user), model.Automatic, ct));
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(15));
            while (await ProviderProcess.Connected(db, true, ready.Token) < users.Count(Local) ||
                   await ProviderProcess.Connected(db, false, ready.Token) < users.Length - users.Count(Local))
                await Task.Delay(100, ready.Token);
            if (providers.Select(p => p.Id).Distinct().Count() != 3)
                throw new InvalidOperationException("Independent provider processes required.");
            Console.WriteLine($"Ready: three JWT desktop processes [{string.Join(", ", providers.Select(p => p.Id))}].");
        }
        bool queued = args.Contains("--queued");
        if (!queued) await StartProvidersAsync();
        using var owner = new Requester(host.BaseAddress, storage.Port, identity.Issue(requester),
            personal ? identity.Issue(users[0]) : null, mixed ? requester : null);
        await owner.VerifyAnonymousDeniedAsync(ct);
        var frontend = await owner.RunAsync(model, db, workerTokens, rates, download, args.Contains("--template-api"),
            args.Contains("--import-minilm"), queued ? StartProvidersAsync : null, ct);
        using var current = Process.GetCurrentProcess();
        var bytes = current.WorkingSet64 + providers.Sum(p => p.WorkingSet) + storage.WorkingSet;
        var summaries = await Task.WhenAll(providers.Select(p => p.FinishAsync(ct)));
        long isolated = summaries.Sum(s => s.IsolatedBytes);
        Console.WriteLine($"Working set after inference: API + requester + Azurite + providers + workers {(bytes + isolated) / 1048576d:F1} MiB, " +
            $"including {isolated / 1048576d:F1} MiB in isolated workers.");
        foreach (var summary in summaries)
        {
            // A dynamically quantized single batch is a strict chain. Idle PCs are legal in this case.
            if (model.Batches == 1 && summary.Executions == 0) continue;
            if (summary.Executions == 0 || summary.Sent == 0 || summary.Received == 0)
                throw new InvalidOperationException("A provider did not perform inference.");
#if ISOLATE_ONNX
            if (summary.Starts < 1 || summary.Starts + summary.Replacements + summary.Reuses != summary.Executions)
                throw new InvalidOperationException("An inference job bypassed the isolated worker.");
#endif
            Console.WriteLine($"PID {summary.Id}: {summary.Executions} inference jobs, {summary.Starts} process starts, " +
                $"{summary.Replacements} model changes, {summary.Reuses} session reuses, " +
                $"{summary.Received:N0} B read, {summary.Sent:N0} B written.");
        }
        if (summaries.Sum(p => p.Executions) < model.Batches * ModelCase.Stages)
            throw new InvalidOperationException("Missing provider executions.");
        if (args.Contains("--check-ui")) await frontend.VerifyAsync(host.BaseAddress, storage.Port, identity.Issue(requester), ct);
        Console.WriteLine("PASS ONNX desktop cluster, authenticated HTTP + SignalR + LocalDB + Azurite.");
    }
    finally
    {
        download.Resume();
        timings.Report();
        await Task.WhenAll(providers.Select(p => p.DisposeAsync().AsTask()));
    }
}
finally
{
    var active = db.Database.GetDbConnection();
    if (active.DataSource != connection.DataSource || active.Database != connection.InitialCatalog)
        throw new InvalidOperationException("Unexpected test catalog.");
    if (!await db.Database.EnsureDeletedAsync())
        throw new InvalidOperationException("Failed to remove the test catalog.");
}
return 0;
