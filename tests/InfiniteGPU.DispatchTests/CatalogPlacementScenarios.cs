using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        internal async Task VerifyCatalogPlacementAsync(CatalogCase[] cases, string metadata, ReplayHub router,
            AppDbContext db, string webview, int workers)
        {
            var forms = await CatalogForm.ReadAsync(webview, ct);
            var model = forms.Select(f => Present(f.Body["definition"]?["model"]).GetValue<string>()).Distinct().Single();
            var item = cases.Single(c => (c.Variant ?? c.Repository) == model);
            Require(item.Outcome == "inspected" && item.Tasks.Length == 2 && forms.Length == 6);
            using var upstream = new HubSurvey.Audit(metadata, true, item.Repository);
            using var transport = new HttpMessageInvoker(upstream, false);
            router.Current = transport;
            var signature = Present(await SelectCatalogModelAsync(item, db));
            long bytes = upstream.Bytes;
            int requests = upstream.Requests;
            string[] users = [Requester, Provider, Other];
            var balances = new Dictionary<string, decimal>();
            foreach (var user in users) balances[user] = await TestQueries.Balance(db, user, ct);
            int placed = 0;
            foreach (string task in item.Tasks)
            {
                var selected = await SelectVideoOperationAsync(item, signature, task);
                var operation = forms.Where(form => form.For(selected)).ToArray();
                Require(operation.Length == 3 && operation.Select(x => x.Target).ToHashSet().SetEquals(Enum.GetValues<RunTarget>()));
                foreach (var form in operation)
                {
                    Require(LiveWorkers.Count == 0);
                    Console.WriteLine($"PLACEMENT {model} {task} {form.Target}");
                    await PlaceCatalogFormAsync(db, selected, form, workers);
                    Require(upstream.Blocker == null && upstream.Requests == requests && upstream.Bytes == bytes);
                    foreach (var user in users) Require(await TestQueries.Balance(db, user, ct) == balances[user]);
                    placed++;
                }
            }
            router.Current = null;
            Require(placed == forms.Length && LiveWorkers.Count == 0);
            Console.WriteLine($"PASS offline placement: {placed} WebView requests, one SQL lease and cancellation " +
                "per request, no results, credits or debits.");
        }

        private async Task PlaceCatalogFormAsync(AppDbContext db, ModelSignature signature, CatalogForm form, int workers)
        {
            var (id, quote) = await CreateCatalogFormAsync(signature, form);
            var (initial, price, spec) = await ReadCatalogAdmissionAsync(db, id, signature, quote, form.Target, null);
            var pending = Present(JsonSerializer.Deserialize<WaitingPipelineSpec>(initial.Spec, JsonSerializerOptions.Web));
            Require(spec.AwaitingCapacity && pending.DeferredPipeline != null && pending.AwaitingCapacity &&
                initial.Spec.StartsWith(PipelineSpec.WaitingPrefix, StringComparison.Ordinal));
            string uri = Present(initial.Model);
            decimal hourly = price.ConservativeHourly;
            Console.WriteLine($"  queued peak={initial.Ram} first={initial.FirstStage} disk={initial.Disk} " +
                $"USD {quote.MaximumUsd} hourly={FrozenPrice.Usd(hourly)}");
            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            await using var fleet = new CatalogPlacementFleet(services, form.Target, uri, hourly,
                signature.Runtime == PipelineBundle.ComponentRuntime, ct);
            bool distributed;
            try
            {
                var job = pending.Pipeline;
                var saved = await services.GetRequiredService<IModelCatalogReader>()
                    .ReadSelectedAsync(job.Model, job.Revision, job.ComponentPins, ct, job.Adapter);
                var bundle = saved.ForSavedOperation(job.Pipeline, job.Revision, job.Runtime);
                Require(bundle.CacheKey == uri && bundle.SupportsAssignment(job.Pipeline, job.Runtime));
                Require((await fleet.OffersAsync()).Length == 0);
                await fleet.AddExcludedAsync();
                Require((await fleet.OffersAsync()).Length == 0);
                Require(await fleet.Queue.RefitAsync(Guid.Empty, ct) == (initial.Step, false));

                await fleet.AddAsync(4, 1);
                Require(await TryRefitAsync() == null);
                await fleet.RemoveOnlyAsync();
                for (int i = 0; i < workers; ++i) await fleet.AddAsync(16, 14);
                var fit = await TryRefitAsync(compareSingle: workers == 1 && form.Target == RunTarget.Personal);
                foreach (var (total, free) in new[] { (32, 28), (48, 42), (64, 56), (96, 88) })
                {
                    if (fit != null) break;
                    if (workers == 1) await fleet.RemoveOnlyAsync();
                    await fleet.AddAsync(total, free);
                    fit = await TryRefitAsync();
                }
                var plan = Present(fit, "No feasible SQL placement at the reported capacities.");
                await CheckCatalogLeaseAsync(db, id, signature, initial, price, pending, bundle, fleet, plan);
                distributed = plan.Distributed;

                async Task<PipelineSchedule?> TryRefitAsync(bool compareSingle = false)
                {
                    var offers = await fleet.OffersAsync();
                    Console.WriteLine($"  offers {fleet.Summary} usable_max={offers.Max(d => d.MemoryBytes)} " +
                        $"usable_disk={offers.Max(d => d.DiskBytes)}");
                    Require(LiveWorkers.CanRefit && (await fleet.Dispatch.ReserveConnectedAsync(ct)).Count == 0);
                    var result = await fleet.Queue.RefitAsync(Guid.Empty, ct);
                    // Re-evaluate the exact saved sizes on the same offers so a capacity refusal
                    // is distinguishable from a failed lookup or an ignored queue entry.
                    PipelineSchedule? expected;
                    try { expected = PipelineSchedule.Refit(pending, bundle, offers, 1); }
                    catch (StageCapacityException error)
                    {
                        Console.WriteLine($"    BLOCKED blocks=[{error.Block},{error.Stage.Range.End}) " +
                            $"ram={error.Stage.MemoryBytes} disk={error.RequiredDisk} {PipelineSchedule.CapacityMessage(error)}");
                        expected = null;
                    }
                    catch (StageLimitException)
                    {
                        Console.WriteLine($"    BLOCKED maximum stages={Present(pending.DeferredPipeline).Policy.MaxStages}");
                        expected = null;
                    }
                    Require(result == (initial.Step, expected != null));
                    if (compareSingle)
                        foreach (var estimate in CompareSingleCapacity(pending, bundle, offers.Single(), expected))
                            Console.WriteLine(estimate);
                    if (expected == null)
                    {
                        Require(await ReadCatalogPlan(db, id, ct) == initial);
                        Require((await fleet.Dispatch.ReserveConnectedAsync(ct)).Count == 0);
                    }
                    return expected;
                }
            }
            finally { await CancelCatalogFormAsync(id); }
            Require(await TestQueries.State(db, initial.Step, ct) is { Parent: TaskState.Failed, Status: SubtaskStatus.Failed,
                Leases: 1, LiveLeases: 0, Earnings: 0, Debits: 0, Retry: false, Progress: 0, Result: null });
            if (distributed)
                Require(await TestQueries.Plan(db, id, ct) is { Status: ExecutionPlanStatus.Failed, Finished: true });
            Console.WriteLine("  PASS cancelled, lease released, zero debit and earnings");
        }
    }
}
