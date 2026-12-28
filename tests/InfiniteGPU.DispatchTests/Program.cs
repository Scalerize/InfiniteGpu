using InfiniteGPU.DispatchTests;

if (args is ["--delegation-session"]) { DelegationSessionChecks.Run(); return; }
if (args is ["--flax-headers"]) { CheckpointHeaderChecks.Run(); return; }
if (args is ["--media-envelope"]) { MediaEnvelopeChecks.Run(); return; }
if (args is ["--operation-evidence"]) { await OperationEvidenceChecks.RunAsync(); return; }
if (args is ["--speech-schedule", .. var speech]) { await SpeechScheduleChecks.RunAsync(speech); return; }

var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("TestHost/appsettings.json", optional: false).Build();

bool pipelines = args is ["--pipelines-real", ..];
#if !DISPATCH_REAL_PIPELINES
if (pipelines)
    throw new PlatformNotSupportedException("Use a Windows build with -p:EnableRealPipelines=true to run --pipelines-real.");
#endif
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(
    pipelines ? 30 : args is ["--guidance-workers", _] or
        ["--catalog-plans" or "--catalog-placement" or "--catalog-single", ..] ? 12 : 4));
await using var database = new TestDatabase(settings, timeout.Token);
await database.CreateAsync();
var scenarios = new DispatchScenarios(database);
if (args is ["--authentication"]) { await scenarios.AuthenticationAsync(); return; }
if (args is ["--recaptcha"]) { await scenarios.RecaptchaAsync(); return; }
if (args is ["--requester-cleanup", var cleanupBlob]) { await scenarios.RequesterCleanupAsync(cleanupBlob); return; }
if (args is ["--phone-sharing"]) { await scenarios.PhoneSharingAsync(); return; }
if (args is ["--device-profiles"]) { await scenarios.DeviceProfilesAsync(); return; }
if (args is ["--automatic-onnx"]) { await scenarios.AutomaticOnnxAsync(); return; }
if (args is ["--region-sessions"]) { await scenarios.RegionSessionsAsync(); return; }
if (args is ["--engine-v2"]) { await scenarios.EngineV2Async(); return; }
if (args is ["--catalog-v2", var directory]) { await scenarios.ReplayCatalogAsync(directory); return; }
if (args is ["--catalog-v2", var catalog, "--export-ui", var destination])
{
    await scenarios.ReplayCatalogAsync(catalog, destination);
    return;
}
if (args is ["--catalog-plans" or "--catalog-placement" or "--catalog-single", var recordings, .. var options])
{
    int placementWorkers = args[0] switch { "--catalog-single" => 1, "--catalog-placement" => 4, _ => 0 };
    string? proof = options is [.., "--webview", var json] ? json : null;
    if (proof != null) options = options[..^2];
    if (placementWorkers > 0 && (proof == null || options.Length > 1 || options is ["--webview"]))
        throw new ArgumentException($"Expected {args[0]} <directory> [azurite.js] --webview <requests.json>.");
    if (options.Length > 1 || options is ["--webview"])
        throw new ArgumentException("Expected --catalog-plans <directory> [azurite.js] [--webview <requests.json>].");
    await scenarios.CatalogPlansAsync(recordings, options.SingleOrDefault(), proof, placementWorkers);
    return;
}
if (args is ["--adapter-v2", var source]) { await scenarios.AdapterCatalogAsync(source); return; }
if (args is ["--sgd-plan"]) { await scenarios.SgdPlanAsync(); return; }
if (args is ["--iteration-plan"]) { await scenarios.IterationPlanAsync(); return; }
if (args is ["--cpu-placement"]) { await scenarios.CpuPlacementAsync(); return; }
if (args is ["--guidance"]) { await scenarios.GuidanceAsync(); return; }
if (args is ["--guidance-workers", var fixture])
{
#if DISPATCH_REAL_PIPELINES
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    await scenarios.GuidanceWorkersAsync(fixture);
    return;
#else
    throw new PlatformNotSupportedException("Build with -p:EnableRealPipelines=true on Windows.");
#endif
}
if (args is ["--activations"]) { await scenarios.ActivationsAsync(); return; }
if (args is ["--task-results"]) { await scenarios.TaskResultsAsync(); return; }
if (args is ["--public-training-results", ..] && args.Length <= 2)
{
    await scenarios.PublicTrainingResultsAsync(args.ElementAtOrDefault(1));
    return;
}
#if DISPATCH_REAL_PIPELINES
if (pipelines)
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    await scenarios.RealPipelinesAsync(args[1..]);
    return;
}
#endif
if (args is ["--newsletter"]) { await scenarios.NewsletterAsync(); return; }
if (args is ["--keys"]) { await scenarios.ApiKeysAsync(); return; }
if (args is ["--files", ..] && args.Length is 2 or 3) { await scenarios.ApiFilesAsync(args[1], args.ElementAtOrDefault(2)); return; }
if (args is ["--files", ..]) throw new ArgumentException("Expected --files <path to azurite/dist/src/blob/main.js> [spoken.flac]");
if (args is ["--templates" or "--templates-online"]) { await scenarios.TemplatesAsync(args[0].EndsWith("-online")); return; }
if (args is ["--placement"]) { await scenarios.LivePlacementAsync(); return; }
if (args is ["--tensor-queue"]) { await scenarios.TensorQueueAsync(); return; }
if (args is ["--waiting"]) { await scenarios.WaitingPipelinesAsync(); return; }
if (args is ["--pricing"]) { await scenarios.MeteringAsync(); return; }
if (args is ["--pricing-admission"]) { await scenarios.PricingAdmissionAsync(); return; }
if (args is ["--training-quotes"]) { await scenarios.TrainingQuotesAsync(); return; }
if (args is ["--public-tasks", ..] && args.Length <= 2) { await scenarios.PublicTasksAsync(args.ElementAtOrDefault(1)); return; }
if (args is ["--stripe-mode"])
{
    await scenarios.RunStripeModeAsync();
    return;
}
if (args is ["--compatibility"])
{
    await scenarios.RunCompatibilityAsync();
    return;
}
if (args is ["--ingress"])
{
    await scenarios.RunIngressAsync();
    return;
}
if (args is ["--finance"])
{
    await scenarios.RunFinanceAsync();
    return;
}
if (args is ["--host"])
{
    await scenarios.RunHostAsync();
    return;
}
if (args.Length != 0) throw new ArgumentException("Unknown dispatch scenario.");
await scenarios.RunAsync();
Console.WriteLine("All dispatch scenarios passed.");
