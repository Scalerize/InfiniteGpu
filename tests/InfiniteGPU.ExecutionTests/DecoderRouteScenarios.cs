using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.DispatchTests;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.ExecutionTests;

/// <summary>Optional check against the public metadata of a pinned decoder. Uses the same catalog,
/// budgets and admission code as production. The only device is a test row in an isolated database.</summary>
internal static class DecoderRouteScenarios
{
    private const long MiB = 1L << 20;
    private const long GiB = 1024 * MiB;
    private const string Owner = "local-decoder-route";
    private const string Provider = "local-provider";
    private const string Connection = "test-decoder";

    internal static async Task CheckAsync(TestDatabase database, string repository, string revision)
    {
        var ct = database.Token;
        var settings = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json").Build();
        var limits = settings.GetSection("Language").Get<LanguageOptions>()!;
        settings.GetSection("TaskLimits:Language").Bind(limits);
        var pipelines = settings.GetSection("TaskLimits:Pipelines").Get<PipelineLimits>()!;
        using var hub = new HubClient();
        using var catalog = new ModelCatalog(hub, Options.Create(limits), pipelines.HubPolicy);
        using var cache = new PipelineMetadataCache(Options.Create(new PipelineMetadataOptions()));
        var reader = new ModelCatalogReader(catalog, cache, NullLogger<ModelCatalogReader>.Instance);
        using var routes = new RecentRoutes(Options.Create(limits));
        var scope = new RunContext();
        await using var db = database.Open();
        var prices = new RateCard();
        var store = new LanguageStore(db, database.Clock, Options.Create(prices), scope);
        var language = new LanguageTaskHandler(db, store, catalog, new DispatchWakeup(), null!, routes,
            Options.Create(limits), NullLogger<LanguageTaskHandler>.Instance);
        var inspector = new ModelInspector(reader, null!, Options.Create(pipelines), Options.Create(limits),
            null!, scope, language, null!);
        var published = await inspector.InspectAsync(Owner, new(repository, revision), ct);
        var definition = new TemplateDefinition(published.Source, repository, published.Inputs, published.Outputs,
            revision, published.Pipeline, MaxNewTokens: 1);
        var prompt = new Dictionary<string, JsonElement> { ["prompt"] = JsonSerializer.SerializeToElement("1 + 1 =") };
        var inputs = new BoundInputs([prompt], 0);
        var selection = await inspector.SelectAsync(definition, inputs, ct);
        var decoder = DecoderSubmission.Create(Guid.NewGuid(), "Placement", definition, inputs, selection, limits)
            ?? throw new InvalidDataException("A plain prompt did not reach the native decoder.");
        Require(decoder.Command.Model == published.Model && decoder.Command.Revision == revision &&
            decoder.Command is { Prompt: "1 + 1 =", WorkerCount: 0, MaxNewTokens: 1 });
        Require(selection.Signature.Pipeline == "text-generation");

        db.Users.AddRange(new Entity.ApplicationUser { Id = Owner, UserName = Owner, Balance = 20 },
            new Entity.ApplicationUser { Id = Provider, UserName = Provider });
        foreach (var (free, disk) in new[] { (4_000_000_000, 500L), (4 * GiB, 2L), (4 * GiB, 32L) })
        {
            string connection = $"{Connection}-{disk}";
            decoder = decoder with { Command = decoder.Command with { TaskId = Guid.NewGuid() } };
            scope.Quote = null;
            var device = new Entity.Device
            {
                ProviderUserId = Provider, DeviceIdentifier = connection, LastConnectionId = connection,
                TotalRamBytes = 16 * GiB, AvailableRamBytes = free * 3 / 4, AvailableDiskBytes = disk * GiB,
                LanguageMemoryBytes = 3 * GiB, LanguageCacheBytes = Math.Max(1, disk - 8) * GiB, MaxConcurrentTasks = 1,
                ProtocolVersion = HardwareCapabilitiesDto.TensorProtocol, IsConnected = true, NetworkMbps = 20,
                SupportsPipelines = true, PipelineRuntime = PipelineBundle.Runtime, SupportsLanguage = true,
                CapabilitiesMeasuredAtUtc = database.Clock.GetUtcNow().UtcDateTime
            };
            db.Devices.Add(device);
            await db.SaveChangesAsync(ct);
            var worker = new WorkerConnection(device.Id, Provider, connection)
            {
                Capabilities = new HardwareCapabilitiesDto { SupportsLanguage = true, ProtocolVersion = device.ProtocolVersion }
            };
            LiveWorkers.Register(worker);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    database.Sql.Reset();
                    long start = Stopwatch.GetTimestamp();
                    var plan = await language.PreviewAsync(decoder.Command, Owner, decoder.Pipeline, ct);
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    Require(!plan.Queued && plan.WorkersOnline == 1 && plan.Stages.Count == 1);
                    var stage = plan.Stages.Single();
                    Require(stage.PeakBytes <= device.AvailableRamBytes * .8m && stage.DiskBytes <= device.LanguageCacheBytes);
                    Require(database.Sql.Statements.Length == 2 &&
                        database.Sql.Statements.Count(s => s.Contains("Dispatch.Offers")) == 1);
                    var price = plan.Inference(prices, 1, decoder.Pipeline);
                    if (decoder.Pipeline != null)
                        Require(price.Limit == 71 && price.OutputLimit == 1 && price.Profile == "decoder-cpu");
                    scope.Quote = price;
                    Console.WriteLine($"PASS {published.Pipeline} -> {selection.Signature.Pipeline}, one PC, {free} B free, " +
                        $"{stage.PeakBytes / (double)MiB:F2} MiB RAM, {stage.DiskBytes / (double)MiB:F2} MiB disk, " +
                        $"{database.Sql.Statements.Length} SQL, {elapsed.TotalMilliseconds:F2} ms including SQL.");
                }

                var created = await language.AdmitAsync(decoder.Command, Owner, null, ct, decoder.Pipeline);
                Require(!created.Replayed && created.Job.Id == decoder.Command.TaskId);
                db.ChangeTracker.Clear();
                var scheduler = new TaskAssignmentService(new DispatchStore(db, database.Clock, database.Options,
                    Options.Create(limits), routes), new DispatchWakeup(), new ExecutionPlanService(db, database.Clock),
                    new DistributedTrainingService(db), database.Options, NullLogger<TaskAssignmentService>.Instance,
                    new FixtureArtifacts(db));
                var grants = await scheduler.ReserveBatchAsync([device.Id], ct);
                Require(grants.Count == 1);
                var grant = grants.Single();
                var allowed = await store.AuthorizeAsync(new(grant.Subtask.Id, grant.LeaseId), Provider, ct);
                database.Sql.Reset();
                var (group, _) = await store.ActiveAsync(allowed, limits, ct);
                Require(database.Sql.Statements.Length == 1);
                var assignment = group.Single().Assignment;
                var job = assignment.Job;
                Require(job.Model.Commit == revision && job.Layers.Length == 1 && assignment.Prompt == decoder.Command.Prompt);
                var reads = PipelinePlanner.ColdReads(job.Model.Config.Shape, job.Workload, job.Layers[0],
                    assignment.StorageLimitBytes ?? 0);
                Require(assignment.StartupSeconds + assignment.WorkSeconds <= limits.StartupSeconds + limits.WorkSeconds +
                    limits.AdditionalTransferSeconds);
                Require(!job.Workload.PhaseWeights || assignment.StorageLimitBytes <= device.LanguageCacheBytes);
                // One full cold pass must fit at the reference rate when there is enough total time.
                const long rate = 20 * 125000;
                if ((reads.PreparationBytes + reads.PassBytes) / rate <= limits.AdditionalTransferSeconds)
                {
                    Require(assignment.StartupSeconds * rate >= reads.PreparationBytes);
                    Require(assignment.WorkSeconds * rate >= reads.PassBytes);
                }
                Require(assignment.WeightReadSeconds == 0 && assignment.LinkSeconds == limits.IdleSeconds);
                Console.WriteLine($"PASS lease, phase reads {job.Workload.PhaseWeights}, chunk {job.Workload.ChunkTokens}, " +
                    $"startup {reads.PreparationBytes} B / {assignment.StartupSeconds} s, reload {reads.PassBytes} B / " +
                    $"{assignment.WorkSeconds} s, 1 cohort read.");
            }
            finally { LiveWorkers.Remove(worker); }
        }
    }
}
