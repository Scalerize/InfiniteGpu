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
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.DispatchTests;
using InfiniteGPU.OnnxClusterTests;
using InfiniteGPU.TrainingTests.Integration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using User = InfiniteGPU.Backend.Data.Entities.ApplicationUser;

if (args is ["--capture-training", var trainingDirectory])
    return await CaptureTrainingCheck.RunAsync(trainingDirectory);

if (args is ["--capture-hub", var selector, var directory, .. var captureOptions])
    return await CaptureHubCheck.RunAsync(selector, directory, captureOptions);

if (args is ["--public-pair", var pairDirectory])
    return await PublicPairCheck.RunAsync(pairDirectory);

if (args is ["--tied-checkpoint", var tiedDirectory])
    return await TiedCheckpointCheck.RunAsync(tiedDirectory);

bool phoneRecovery = args is ["--azurite", _, "--fixtures", _, "--regions", "--phone-recovery"];
if (phoneRecovery) args = args[..^1];
bool computeOnly = args is ["--compute-only", ..];
if (computeOnly)
{
    ProviderProcess.VerifyComputeInstallation();
    args = args[1..];
}

// The dynamic fixture also stages the verified runtime in its own AppContainer.
bool training = args.Contains("--sgd");
bool regions = args.Contains("--regions");
bool wide = args.Contains("--wide");
bool eager = args.Contains("--eager");
bool delegatedTraining = args.Contains("--training");
bool recoverTraining = args.Contains("--recover");
bool outputReuse = args.Contains("--reuse-output");
bool switchProvider = args.Contains("--switch-provider");
bool reuse = args.Contains("--reuse") || outputReuse;
bool overlap = args.Contains("--overlap");
static bool FrozenFlag(string flag) => flag is "--frozen-text" or "--frozen-peft" or
    "--frozen-half" or "--frozen-bfloat" or "--frozen-explicit" or "--frozen-scalar" or
    "--frozen-module" or "--frozen-module-mse" or "--frozen-tokens" or "--frozen-diffusers";
string? frozen = args.FirstOrDefault(FrozenFlag);
bool combined = args.Contains("--micro") || frozen != null;
bool matrix = training || args.Contains("--inference-matrix");
static bool ProfileFlag(string flag) => flag is "--temporal" or "--chamfer" or "--volume" or "--quantized" or "--recurrence"
    or "--recurrence-migration" or "--quantized-packed" or "--quantized-packed-cpu" || flag.StartsWith("--", StringComparison.Ordinal) &&
    ArchitectureProfile.Generation(flag[2..]);
string? profile = args.FirstOrDefault(ProfileFlag);
if (matrix) System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(args.Contains("--external-minilm") || args.Contains("--pinned-minilm") ? 50 : args.Contains("--import-minilm") || args is ["--provider"] ? 15 : matrix || regions ? 8 : 3));
var ct = limit.Token;
if (args is ["--provider"]) return await ProviderProcess.RunAsync(ct);
if (args is ["--sharing-restart"]) return await ProviderProcess.VerifySharingRestartAsync(ct);
if (args is not ["--azurite", var script, "--fixtures", var fixtures, ..] ||
    overlap && (!regions || !args.Contains("--mixed")) ||
    reuse && (!regions || overlap || args.Contains("--gradients") || delegatedTraining) ||
    wide && (!regions || overlap || reuse || args.Contains("--gradients") || delegatedTraining) ||
    eager && (!regions || wide || overlap || reuse || delegatedTraining) ||
    outputReuse && args.Contains("--reuse") ||
    switchProvider && !outputReuse ||
    delegatedTraining && (!regions || args.Contains("--gradients") || overlap) || recoverTraining && !delegatedTraining ||
    (regions ? args.Skip(4).Any(flag => flag is not ("--regions" or "--personal" or "--mixed" or "--gradients" or "--training" or "--recover" or "--overlap" or "--reuse" or "--reuse-output" or "--switch-provider" or "--wide" or "--eager")) || computeOnly :
        profile != null ? args.Skip(4).Any(flag => flag is not ("--inference-matrix" or "--personal" or "--mixed") && !ProfileFlag(flag))
        || !matrix || args.Count(ProfileFlag) != 1 :
        matrix ? args.Skip(4).Any(flag => !FrozenFlag(flag) && flag is not ("--sgd" or "--inference-matrix" or "--personal" or "--mixed" or "--onnx-source" or "--simple" or "--strategies" or "--adaptive" or "--queued" or "--collectives" or "--shared-inputs" or "--loss" or "--micro")) :
        args.Skip(4).Any(flag => flag is not ("--tiny" or "--minilm" or "--import-minilm" or "--external-minilm" or "--pinned-minilm" or "--projection" or "--check-ui" or "--template-api" or "--personal" or "--studio-mixed" or "--queued"))) ||
    training && (args.Contains("--simple") || args.Contains("--inference-matrix")) ||
    combined && !training || frozen != null && (args.Contains("--shared-inputs") || args.Contains("--onnx-source") ||
        args.Count(FrozenFlag) != 1) ||
    args.Contains("--strategies") && (training || args.Contains("--simple")) ||
    args.Contains("--adaptive") && (training || args.Contains("--simple") || args.Contains("--strategies")) ||
    args.Contains("--loss") && (!training || !args.Contains("--shared-inputs")) ||
    args.Contains("--collectives") && (training || args.Contains("--shared-inputs")) ||
    (args.Contains("--collectives") || args.Contains("--shared-inputs")) && args.Any(f => f is "--simple" or "--strategies" or "--adaptive" or "--onnx-source") ||
    args.Contains("--simple") && args.Contains("--onnx-source") || args.Contains("--mixed") && args.Contains("--personal") ||
    args.Contains("--queued") && !args.Contains("--projection") && !args.Contains("--studio-mixed") && !args.Contains("--adaptive") ||
    args.Count(flag => flag is "--personal" or "--template-api" or "--studio-mixed") > 1)
    throw new ArgumentException("Expected --azurite <blob/main.js> --fixtures <offline directory> followed by " +
        "--regions --phone-recovery or --regions (--wide | --reuse | --reuse-output [--switch-provider]) [--personal | --mixed] or --regions --training [--recover] [--personal | --mixed] or --regions [--eager] [--gradients] [--personal | --mixed [--overlap]] or " +
        "(--sgd [--micro] [--onnx-source | --shared-inputs [--loss] | --frozen-text | --frozen-peft] | --inference-matrix [--simple | --onnx-source] [--strategies | --adaptive [--queued] | --collectives | --shared-inputs | --temporal | --chamfer | --volume | --quantized | --quantized-packed | --quantized-packed-cpu | --recurrence | --recurrence-migration | --generation-causal | --generation-seq2seq | --generation-image | --generation-audio]) [--personal | --mixed] or " +
        "[--tiny | --minilm | --import-minilm | --external-minilm | --pinned-minilm | " +
        "--projection] [--check-ui] [--template-api | --personal | --studio-mixed] [--queued].");

var personal = args.Contains("--personal");
var mixed = args.Contains("--studio-mixed") || args.Contains("--mixed");
var model = matrix || regions ? null : mixed || args.Contains("--projection") ? ModelCase.Projection() :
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
if (recoverTraining || phoneRecovery) settings["Dispatch:SweepSeconds"] = "2";
if (phoneRecovery) settings["Dispatch:PhoneSharingEnabled"] = "true";
string? frozenRoot = frozen == null ? null : Path.GetFullPath(Path.Combine(fixtures, frozen[2..]));
if (frozenRoot != null) settings["Inference:MaxExternalModelGiB"] = "1";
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
    // Exactly one eligible provider at a time for reuse, without changing production scheduling.
    var users = Enumerable.Range(1, switchProvider || phoneRecovery ? 2 : reuse ? 1 : 3).Select(i => $"onnx-provider-{i}").ToArray();
    db.Users.AddRange(users.Append(requester).Select(id => new User
    {
        Id = id, UserName = id, IsActive = true, Balance = personal && id == requester ? 0m : Requester.OpeningBalance
    }));
    await db.SaveChangesAsync(ct);
    db.ChangeTracker.Clear();

    await using var storage = await LocalStorage.StartAsync(script, ct);
    var identity = new LoopbackIdentity(lifetimeMinutes: args.Contains("--import-minilm") || model?.Pinned == true ? 16 : matrix || regions ? 9 : 4);
    var download = new FirstDownload();
    var timings = new LeaseTimings();
    var grants = new ComputeGrants();
    var pressure = new SgdCapacity();
    var simultaneous = overlap ? new MixedRegionOverlap(options) : null;
    var recovery = recoverTraining ? new RegionTrainingRecovery() : null;
    await using var host = await LoopbackHost.StartAsync(options, settings, ct, services =>
    {
        identity.Configure(services);
        services.AddSingleton(grants);
        services.AddSingleton<HubLifetimeManager<TaskHub>, ComputeGrants.Transport>();
        services.AddSignalR(options =>
        {
            options.AddFilter(timings);
            if (matrix) options.AddFilter(pressure);
            if (simultaneous != null) options.AddFilter(simultaneous);
            if (recovery != null) options.AddFilter(recovery);
        });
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
        if (phoneRecovery)
        {
            download.Resume();
            using var phoneOwner = new Requester(host.BaseAddress, storage.Port, identity.Issue(requester), grants);
            await phoneOwner.VerifyAnonymousDeniedAsync(ct);
            await phoneOwner.RunPhoneRecoveryAsync(storage.Port, options, requester, users, id => identity.Issue(id), ct);
            grants.Verify(timings.Submissions, personal, mixed, computeOnly, interrupted: true);
            return 0;
        }
        bool measure = combined || matrix && !training && !args.Any(flag =>
            flag is "--adaptive" or "--collectives" or "--shared-inputs" or "--simple");
        bool Local(string user) => personal || mixed && user == users[0];
        var workerTokens = users.Select(user => Local(user) ? requester : user).Distinct()
            .ToDictionary(user => user, user => identity.Issue(user), StringComparer.Ordinal);
        ProviderProcess.Summary? retired = null;
        async Task StartProvidersAsync()
        {
            string[] active = switchProvider ? [users[retired == null ? 0 : 1]] : users;
            foreach (var user in active)
                providers.Add(await ProviderProcess.StartAsync(host.BaseAddress, storage.Port, user,
                    workerTokens[Local(user) ? requester : user], Local(user), model?.Automatic == true ||
                        args.Contains("--adaptive") || !training && args.Contains("--shared-inputs"), measure, ct, frozenRoot,
                        computeOnly, expectRelease: reuse && (!switchProvider || retired != null)));
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(15));
            while (await ProviderProcess.Connected(db, true, ready.Token) < active.Count(Local) ||
                   await ProviderProcess.Connected(db, false, ready.Token) < active.Length - active.Count(Local))
                await Task.Delay(100, ready.Token);
            if (providers.Select(p => p.Id).Distinct().Count() != active.Length)
                throw new InvalidOperationException("Independent provider processes required.");
            Console.WriteLine(reuse ? "Ready: authenticated desktop provider." :
                $"Ready: three JWT desktop processes [{string.Join(", ", providers.Select(p => p.Id))}].");
        }
        async Task SwitchProviderAsync()
        {
            var first = providers.Single();
            retired = await first.FinishAsync(ct);
            await first.DisposeAsync();
            providers.Clear();
            using var until = CancellationTokenSource.CreateLinkedTokenSource(ct);
            until.CancelAfter(TimeSpan.FromSeconds(30));
            while (await ProviderProcess.Connected(db, Local(users[0]), until.Token) != 0)
                await Task.Delay(100, until.Token);
            await StartProvidersAsync();
        }
        bool queued = args.Contains("--queued");
        if (!queued) await StartProvidersAsync();
        var measurements = measure ? await ArchitectureProfile.OpenAsync(profile?[2..], fixtures, providers, ct) : null;
        using var owner = new Requester(host.BaseAddress, storage.Port, identity.Issue(requester), grants,
            personal ? identity.Issue(users[0]) : null, mixed ? requester : null, recovery);
        await owner.VerifyAnonymousDeniedAsync(ct);
        FrontendProbe? frontend = null;
        int expectedExecutions;
        long expectedReads = 0;
        if (regions)
        {
            download.Resume();
            bool gradients = args.Contains("--gradients");
            if (wide) await owner.RunWideRegionsAsync(ct);
            else if (delegatedTraining) await owner.RunTrainingRegionsAsync(fixtures, recovery, ct);
            else if (reuse) expectedReads = await owner.RunRepeatedRegionAsync(outputReuse,
                switchProvider ? SwitchProviderAsync : null, ct);
            else if (simultaneous != null)
                await simultaneous.RunAsync(token => owner.RunDelegatedAsync(fixtures, gradients, token),
                    owner.RunIndependentRegionAsync, ct);
            else await owner.RunDelegatedAsync(fixtures, gradients, ct, eager);
            expectedExecutions = delegatedTraining ? Requester.TrainingRegions :
                (wide ? 3 : Requester.BranchCalls(gradients, eager)) + (overlap ? 1 : 0);
        }
        else if (matrix)
        {
            download.Resume();
            expectedExecutions = training
                ? await owner.RunSgdAsync(fixtures, args.Contains("--onnx-source"), args.Contains("--shared-inputs"),
                    args.Contains("--loss"), db, pressure, ct, combined, frozenRoot, measurements, compile: computeOnly)
                : await owner.RunInferenceMatrixAsync(fixtures, args.Contains("--simple"), args.Contains("--onnx-source"),
                    args.Contains("--strategies"), args.Contains("--adaptive"), args.Contains("--collectives"),
                    args.Contains("--shared-inputs"), db, pressure, measurements,
                    workerTokens.First(item => personal || item.Key != requester).Value, queued ? StartProvidersAsync : null, ct);
        }
        else
        {
            frontend = await owner.RunAsync(model!, db, workerTokens, rates, download, args.Contains("--template-api"),
                args.Contains("--import-minilm"), queued ? StartProvidersAsync : null, ct);
            expectedExecutions = model!.Batches * ModelCase.Stages;
        }
        using var current = Process.GetCurrentProcess();
        var bytes = current.WorkingSet64 + providers.Sum(p => p.WorkingSet) + storage.WorkingSet;
        var summaries = await Task.WhenAll(providers.Select(p => p.FinishAsync(ct)));
        if (retired != null) summaries = [retired, .. summaries];
        measurements?.VerifyTotals(summaries);
        long isolated = summaries.Sum(s => s.IsolatedBytes);
        Console.WriteLine($"Working set after execution: API + requester + Azurite + providers + workers {(bytes + isolated) / 1048576d:F1} MiB, " +
            $"including {isolated / 1048576d:F1} MiB in isolated workers.");
        foreach (var summary in summaries)
        {
            // A dynamically quantized single batch is a strict chain. Idle PCs are legal in this case.
            if ((matrix || regions || model?.Batches == 1) && summary.Executions == 0 && summary.Reducers == 0) continue;
            if (summary.Executions + summary.Reducers == 0 || summary.Sent == 0 || summary.Received == 0)
                throw new InvalidOperationException("A provider did not perform computation.");
#if ISOLATE_ONNX
            int isolatedInferences = summary.Starts + summary.Replacements + summary.Reuses;
            if (!training && summary.Starts < 1 || isolatedInferences + summary.Trainers != summary.Executions)
                throw new InvalidOperationException($"Unexpected isolated worker counts. Acknowledged {summary.Executions}, " +
                    $"isolated inferences {isolatedInferences}, trainers {summary.Trainers}.");
#endif
            Console.WriteLine($"PID {summary.Id}: {summary.Executions - summary.Trainers} inference jobs, " +
                $"{summary.Trainers} trainers, {summary.Reducers} reducers, {summary.Steps} gradient commits, {summary.Starts} process starts, " +
                $"{summary.Replacements} model changes, {summary.Reuses} session reuses, " +
                $"{summary.Received} B read, {summary.Sent} B written.");
        }
        if (summaries.Sum(p => p.Executions) < expectedExecutions)
            throw new InvalidOperationException("Missing provider executions.");
        if (outputReuse) grants.VerifyOutputReuse(switchProvider);
        if (switchProvider)
        {
            if (summaries.Length != 2 || summaries.Any(s => s is not { Executions: 1, Starts: 1, Reuses: 0 } ||
                s.Received != expectedReads) || summaries[1].IsolatedBytes != 0 || grants.RegionReleases != 1)
                throw new InvalidOperationException("The replacement did not load exactly the confirmed physical sources.");
            Console.WriteLine($"PASS region output, switched provider, two grants, read {expectedReads} bytes per provider, no sender retry.");
        }
        else if (reuse)
        {
            if (summaries is not [{ Executions: 2, Starts: 1, Replacements: 0, Reuses: 1, IsolatedBytes: 0 }] ||
                grants.RegionReleases != 1 ||
                summaries[0].Received != expectedReads)
                throw new InvalidOperationException("Unexpected source transfers or isolated session reuse.");
            Console.WriteLine($"PASS region same-provider reuse, 2 grants, 1 process, 1 compiled session, {expectedReads} bytes read.");
            Console.WriteLine("PASS region one SignalR release retired the isolated worker before its idle deadline.");
        }
        if (training && (summaries.Sum(p => p.Trainers) != (combined ? 0 : Requester.InputRanks(args.Contains("--shared-inputs"))) * Requester.TrainingRounds ||
            summaries.Sum(p => p.Reducers) != (combined ? 0 : Requester.TrainingRounds) ||
            summaries.Sum(p => p.Steps) != (combined ? 3 : 2) * Requester.TrainingRounds))
            throw new InvalidOperationException("Missing isolated training operations.");
        if (args.Contains("--check-ui")) await frontend!.VerifyAsync(host.BaseAddress, storage.Port, identity.Issue(requester), ct);
        grants.Verify(timings.Submissions, personal, mixed, computeOnly, recovery != null);
        Console.WriteLine($"PASS worker protocol V{HardwareCapabilitiesDto.ProfileProtocol}, profiled registration.");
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
