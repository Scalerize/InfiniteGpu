using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Finance;
using InfiniteGPU.Backend.Features.Finance.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    internal async Task RunStripeModeAsync()
    {
        await SeedAsync();
        int calls = 0;
        var gateway = new FakeGateway
        {
            BeforeCard = _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; }
        };
        await using var app = await StartHostAsync(gateway, false);
        try
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var keys = app.Services.GetRequiredService<IOptions<StripeKeys>>().Value;
            Require(await db.Users.Where(u => u.Id == Requester)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.SecurityStamp, InitialStamp), _ct) == 1);
            var token = Jwt(app, Requester);
            using var http = HostClient(app);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            const string header = "X-InfiniteGPU-Stripe-Mode";
            const string message = "Payments are temporarily unavailable while the service is being updated. Please try again later.";
            string sample = RandomNumberGenerator.GetHexString(32);

            async Task CheckAsync(bool accepted, params string[] modes)
            {
                var id = Guid.NewGuid();
                var count = calls;
                var available = gateway.Cards.Count;
                using var request = new HttpRequestMessage(HttpMethod.Post, TopUp)
                {
                    Content = JsonContent.Create(new { amount = 30, requestId = id })
                };
                if (modes.Length != 0) request.Headers.TryAddWithoutValidation(header, modes);
                database.Sql.Reset();
                using var response = await http.SendAsync(request, _ct);
                if (!accepted)
                {
                    Require(response.StatusCode == HttpStatusCode.ServiceUnavailable,
                        $"Expected 503 for Stripe mode, received {(int)response.StatusCode}.");
                    var body = await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
                    Require(body.EnumerateObject().Count() == 2 &&
                        body.GetProperty("error").GetString() == message &&
                        body.GetProperty("code").GetString() == "stripe_mode_unavailable");
                    Require(calls == count && gateway.Cards.Count == available);
                    Require(!database.Sql.Statements.Any(q => q.Contains("INSERT INTO [Payments]") ||
                        q.Contains("UPDATE [Payments]") || q.Contains("UPDATE [AspNetUsers]")));
                    Require(await FinanceQueries.PaymentByOwner(db, id, Requester, _ct) == null);
                    return;
                }
                Require(response.StatusCode == HttpStatusCode.OK && calls == count + 1 &&
                    gateway.Cards.Count == available + 1);
                Require((await FinanceQueries.PaymentByOwner(db, id, Requester, _ct))?.Status == Entity.PaymentStatus.Pending);
            }

            // Only synthetic options and an injected in-memory gateway are used, even for "live".
            keys.SecretKey = "sk_test_" + sample;
            await CheckAsync(false, "live");
            await CheckAsync(false, "test", "test");
            await CheckAsync(false, "test, live");
            await CheckAsync(false, "other");
            await CheckAsync(false, "");
            await CheckAsync(true, "test");
            await CheckAsync(true);
            keys.SecretKey = "rk_test_" + sample;
            await CheckAsync(true, "test");
            keys.SecretKey = "sk_live_" + sample;
            await CheckAsync(false, "test");
            await CheckAsync(true, "live");
            keys.SecretKey = "rk_live_" + sample;
            await CheckAsync(true, "live");
            keys.SecretKey = "pk_test_" + sample;
            await CheckAsync(false, "test");
            keys.SecretKey = "sk_live_";
            await CheckAsync(false, "live");
            keys.SecretKey = null;
            await CheckAsync(false, "test");
            keys.SecretKey = "sk_live_" + sample;
            keys.WebhookSecret = null;
            await CheckAsync(false, "live");
            Require(calls == 5 && gateway.Cards.Count == 5 && gateway.TransferAttempts == 0 &&
                await TestQueries.Balance(db, Requester, _ct) == 100m);
            Console.WriteLine("PASS 10 rejected Stripe-mode submissions, exact HTTP 503 body, no gateway calls or SQL writes. " +
                "Five accepted with test/live, standard/restricted server keys and legacy clients. Synthetic gateway only.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
