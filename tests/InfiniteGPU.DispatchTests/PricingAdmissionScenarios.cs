using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const decimal SmallestUsd = .000000000001m;

    internal async Task PricingAdmissionAsync()
    {
        await SeedAsync();
        await using var db = database.Open();
        Require(await db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 5);
        var (trainingKey, retryKey) = await ApiAdmissionAsync(db);
        await PayoutAdmissionAsync(db);
        await TrainingAdmissionAsync(db, trainingKey);
        await RetryBudgetAsync(db, retryKey);
        await LegacyAdmissionAsync(db);
        await ReversalsAsync(db);
    }

    private async Task SetBalanceAsync(AppDbContext db, decimal amount) =>
        Require(await db.Users.Where(u => u.Id == Requester)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Balance, amount), _ct) == 1);

    private async Task<Totals> FinancialStateAsync(AppDbContext db) =>
        Present(await StatementQueries.Account(db, Requester, Now.Date, _ct));

    // Synchronize after all replay lookups and before anyone has acquired the owner lock.
    // This makes the failure deterministic even on a single-core runner.
    private sealed class AdmissionBarrier(int callers) : DbCommandInterceptor
    {
        private int _remaining = callers;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile bool Armed;
        internal bool AllArrived => _ready.Task.IsCompletedSuccessfully;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!Armed || AllArrived || !command.CommandText.Contains("[ConcurrencyStamp]", StringComparison.Ordinal))
                return result;
            if (Interlocked.Decrement(ref _remaining) == 0) _ready.TrySetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            return result;
        }
    }

    private readonly record struct Attempt(HttpStatusCode Status, Guid Id);

    private async Task<(Guid Training, Guid Retries)> ApiAdmissionAsync(AppDbContext db)
    {
        const int copies = 4;
        var gate = new AdmissionBarrier(copies);
        // The Kestrel host and direct SQL participants must share the same EF compiled-query model.
        var model = db.Model;
        await using var app = await StartHostAsync(new FakeGateway(), true,
            configure: cfg => cfg["Inference:MaxQueuedPerTask"] = "1024", replace: services =>
            services.ConfigureDbContext<AppDbContext>(o => o.UseModel(model).AddInterceptors(gate)));
        try
        {
            using var http = HostClient(app);
            using var issued = await HostRequestAsync(http, "/api/keys", Jwt(app, Requester),
                new { name = "Admission test", templatesOnly = true, synthetic = true });
            Require(issued.StatusCode == HttpStatusCode.Created);
            var key = await issued.Content.ReadFromJsonAsync<JsonElement>(_ct);
            var id = key.GetProperty("id").GetGuid();
            var secret = Present(key.GetProperty("secret").GetString());
            var template = Guid.NewGuid();
            var modelUri = ArtifactReference.Create(template, Guid.NewGuid(), TaskUploadFileType.Model, "model", "onnx");
            app.Services.GetRequiredService<OnnxWorkloadCache>().Remember(Requester, modelUri, GiB);
            db.RequestTemplates.Add(TemplateStore.ConvertLegacy(new Entity.Task
            {
                Id = template, UserId = Requester, Type = TaskType.Inference, FillBindingsViaApi = true, Name = "Admission",
                OnnxModelBlobUri = modelUri,
                InferenceBindings = [new Entity.TaskInferenceBinding { TensorName = "x", PayloadType = InferencePayloadType.Json }],
                OutputBindings = [new Entity.TaskOutputBinding { TensorName = "y", PayloadType = InferencePayloadType.Json }],
                RequiredRamBytes = GiB, RequiredDiskBytes = GiB
            }, id));
            await SaveAsync(db);
            var api = $"/v1/templates/{template}";
            var payload = new { version = 1, inputs = new { x = new[] { 1 } } };
            using var quotation = await HostRequestAsync(http, api + "/quotes", secret, payload);
            Require(quotation.IsSuccessStatusCode);
            var quote = await quotation.Content.ReadFromJsonAsync<JsonElement>(_ct);
            var amount = decimal.Parse(Present(quote.GetProperty("maximumUsd").GetString()), CultureInfo.InvariantCulture);
            Require(amount > SmallestUsd);
            var body = new { payload.inputs, payload.version, quoteId = quote.GetProperty("quoteId").GetString() };

            async Task<Attempt> Call(string replay, object? alternate = null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, api + "/runs")
                {
                    Content = JsonContent.Create(alternate ?? body)
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                request.Headers.Add("Idempotency-Key", replay);
                using var response = await http.SendAsync(request, _ct);
                if (response.StatusCode != HttpStatusCode.Accepted) return new(response.StatusCode, Guid.Empty);
                var result = await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
                Require(result.GetProperty("synthetic").GetBoolean());
                return new(response.StatusCode, result.GetProperty("taskId").GetGuid());
            }

            async Task Limit(decimal maximum) =>
                Require(await db.ApiKeys.Where(k => k.UserId == Requester && k.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.MonthlyLimitUsd, maximum), _ct) == 1);

            async Task Cancel(Guid taskId)
            {
                using var response = await HostRequestAsync(http, $"/v1/runs/{taskId}/cancel", secret, new { });
                Require(response.IsSuccessStatusCode);
            }

            await SetBalanceAsync(db, amount);
            await Limit(amount);
            gate.Armed = true;
            var repeated = await Task.WhenAll(Enumerable.Range(0, copies).Select(_ => Call("same")));
            Require(gate.AllArrived);
            Require(repeated.All(a => a.Status == HttpStatusCode.Accepted && a.Id == repeated[0].Id),
                $"Concurrent retries returned {string.Join(", ", repeated.Select(a => a.Status))}.");
            Require((await FinancialStateAsync(db)).Reserved == amount);
            Require((await Call("same", new { payload.version, inputs = new { x = new[] { 2 } } })).Status == HttpStatusCode.Conflict);
            await Cancel(repeated[0].Id);
            await Cancel(repeated[0].Id);
            Require((await Call("same")).Id == repeated[0].Id);
            Require((await FinancialStateAsync(db)).Reserved == 0);

            var decimalCap = new { payload.version, payload.inputs, max_cost_usd = .01m };
            var capped = await Call("capped", decimalCap);
            Require(capped.Status == HttpStatusCode.Accepted);
            Require(await Call("capped", new { payload.version, payload.inputs, max_cost_usd = .010m }) == capped);
            Require((await Call("capped", new { payload.version, payload.inputs, max_cost_usd = .02m })).Status == HttpStatusCode.Conflict);
            Require((await Call("capped")).Status == HttpStatusCode.Conflict);
            await Cancel(capped.Id);

            async Task Measure(string tag)
            {
                database.Sql.Reset();
                database.Sql.CaptureSelectTag = tag;
                var accepted = await Call(tag);
                Require(accepted.Status == HttpStatusCode.Accepted);
                var sql = database.Sql.Statements.Where(q => q.StartsWith("-- Pricing.", StringComparison.Ordinal)).ToArray();
                Require(sql.Length == 4 && sql.All(q => q.Contains("[UserId]")));
                var funds = sql.Single(q => q.Contains("Pricing.Funds"));
                Require(funds.Contains("[Balance]") && funds.Contains("SUM(") && funds.Contains("[EstimatedCost]") &&
                    funds.Contains("EXISTS") && funds.Contains("[ReplayKey]") && funds.Contains("[BillingKeyId]"));
                var budget = sql.Single(q => q.Contains("Pricing.Budget"));
                Require(budget.Contains("[MonthlyLimitUsd]") && budget.Contains("[ChargedUsd]") &&
                    budget.Contains("SUM(") && budget.Contains("[CreatedAt]") && budget.Contains("[BillingKeyId]"));
                Require(sql.Single(q => q.Contains("Pricing.Permitted")).Contains("[PublishedVersion]"));
                var pending = sql.Single(q => q.Contains("Pricing.Pending"));
                Require(pending.Contains("COUNT(") && pending.Contains("LEFT JOIN [TaskItems]") &&
                    !pending.Contains("[Subtasks]") && pending.Contains("[TemplateId]") && pending.Contains("[Status]"));
                await database.Sql.InspectPlanAsync(tag, db, _ct);
                await Cancel(accepted.Id);
            }

            await Measure("Pricing.Funds");
            var previous = DateTime.UtcNow.AddMonths(-1);
            db.Tasks.AddRange(Enumerable.Range(0, 128).Select(_ => new Entity.Task
            {
                UserId = Requester, Name = "Closed prior period", CreatedAt = previous, Status = TaskState.Completed,
                BillingKeyId = id, TemplateId = template, EstimatedCost = amount, ChargedUsd = amount
            }));
            await SaveAsync(db);
            await Measure("Pricing.Budget");
            await Measure("Pricing.Pending");
            await Measure("Pricing.Permitted");
            Console.WriteLine("PASS 4 compiled admission reads with a short history or 128 additional prior-month charges.");

            async Task Compete(string prefix, int capacity, HttpStatusCode denied)
            {
                var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Call(prefix + i)));
                Require(results.All(a => a.Status == HttpStatusCode.Accepted || a.Status == denied),
                    $"Expected {denied} or Accepted, got {string.Join(", ", results.Select(a => a.Status))}.");
                var accepted = results.Where(a => a.Status == HttpStatusCode.Accepted).ToArray();
                Require(accepted.Length == capacity && accepted.Distinct().Count() == capacity);
                Require((await FinancialStateAsync(db)).Reserved == capacity * amount);
                await Cancel(accepted[0].Id);
                var next = await Call(prefix + "after-release");
                Require(next.Status == HttpStatusCode.Accepted);
                Require((await FinancialStateAsync(db)).Reserved == capacity * amount);
                await Task.WhenAll(accepted.Skip(1).Append(next).Select(a => Cancel(a.Id)));
                var totals = await FinancialStateAsync(db);
                Require(totals.Reserved == 0 && totals.Spent == 0);
            }

            await SetBalanceAsync(db, 3 * amount - SmallestUsd);
            await Limit(10 * amount);
            await Compete("funds", 2, HttpStatusCode.PaymentRequired);
            await SetBalanceAsync(db, 10 * amount);
            await Limit(4 * amount - SmallestUsd);
            await Compete("quota", 3, HttpStatusCode.TooManyRequests);
            Require((await FinancialStateAsync(db)).Balance == 10 * amount);
            Console.WriteLine("PASS 4 concurrent replays share the last hold. 6 requests admit 2 by balance and 3 by key. Cancellation frees both.");

            // Same template, different plans. The 1,022 prompts have one result leader, while a
            // single example split across three devices has no indexed batch rows.
            var many = Jobs();
            many.TemplateId = template;
            var leader = many.Subtasks.Single().Id;
            many.Items = Enumerable.Range(0, 1022).Select(i => new Entity.TaskItem
            {
                TaskId = many.Id, Position = i, ResultSubtaskId = leader
            }).ToList();
            var split = Jobs(3);
            split.TemplateId = template;
            db.Tasks.AddRange(many, split);
            await SaveAsync(db);
            database.Sql.Reset();
            database.Sql.CaptureSelectTag = "Pricing.Pending";
            var last = await Call("last-slot");
            Require(last.Status == HttpStatusCode.Accepted);
            Require(database.Sql.Statements.Count(q => q.Contains("Pricing.Pending")) == 1);
            await database.Sql.InspectPlanAsync("Template queue with 1023 examples", db, _ct);
            Require((await Call("last-slot")) == last);
            Require((await Call("full")).Status == HttpStatusCode.TooManyRequests);
            await Cancel(last.Id);
            var freed = await Call("full");
            Require(freed.Status == HttpStatusCode.Accepted);
            await Cancel(freed.Id);
            foreach (var task in new[] { many, split })
                Require(await database.Service(db).CancelTaskAsync(task.Id, Requester, _ct));
            Console.WriteLine("PASS queue limit 1024, 1022 prompts on one leader plus one example on three PCs, replay and cancellation.");

            async Task<Guid> Key(string name)
            {
                using var unrestricted = await HostRequestAsync(http, "/api/keys", Jwt(app, Requester),
                    new { name, templatesOnly = false, synthetic = true, monthlyLimitUsd = 10m });
                Require(unrestricted.StatusCode == HttpStatusCode.Created);
                return (await unrestricted.Content.ReadFromJsonAsync<JsonElement>(_ct)).GetProperty("id").GetGuid();
            }
            return (await Key("Training admission"), await Key("Retry admission"));
        }
        finally { await app.StopAsync(_ct); }
    }
}
