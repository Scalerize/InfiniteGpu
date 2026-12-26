using InfiniteGPU.DispatchTests;

if (args is ["--flax-headers"]) { CheckpointHeaderChecks.Run(); return; }
if (args is ["--media-envelope"]) { MediaEnvelopeChecks.Run(); return; }
if (args is ["--speech-schedule", .. var speech]) { await SpeechScheduleChecks.RunAsync(speech); return; }

var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("TestHost/appsettings.json", optional: false).Build();

bool pipelines = args is ["--pipelines-real", ..];
#if !DISPATCH_REAL_PIPELINES
if (pipelines)
    throw new PlatformNotSupportedException("Use a Windows build with -p:EnableRealPipelines=true to run --pipelines-real.");
#endif
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(pipelines ? 30 : 4));
await using var database = new TestDatabase(settings, timeout.Token);
await database.CreateAsync();
var scenarios = new DispatchScenarios(database);
if (args is ["--activations"]) { await scenarios.ActivationsAsync(); return; }
if (args is ["--task-results"]) { await scenarios.TaskResultsAsync(); return; }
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
await scenarios.RunAsync();
Console.WriteLine("All dispatch scenarios passed.");
