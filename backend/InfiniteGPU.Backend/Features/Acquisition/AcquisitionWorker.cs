using System.Net.Http.Headers;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using EarningStatus = InfiniteGPU.Backend.Data.Entities.EarningStatus;
using SettlementStatus = InfiniteGPU.Backend.Data.Entities.SettlementStatus;

namespace InfiniteGPU.Backend.Features.Acquisition;

// Reconcile committed business events independently of dispatch, billing and request latency.
internal sealed class AcquisitionWorker(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration config, ILogger<AcquisitionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await ReconcileAsync(db, DateTime.UtcNow, ct);
                if (config.GetValue<bool>("Acquisition:Google:Enabled")) await DeliverAsync(db, ct);
            }
            // During shutdown SqlClient can surface an attention acknowledgement as error 0
            // instead of OperationCanceledException. Never suppress a server or timeout error.
            catch (SqlException error) when (ct.IsCancellationRequested && error.Errors.Count > 0 &&
                error.Errors.Cast<SqlError>().All(e => e is { Number: 0, State: 0, Class: 11 }))
            {
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Acquisition sync failed ({Type}). Retrying on the next cycle.", e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal static async Task ReconcileAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        var sessions = db.AcquisitionSessions;
        await sessions.Where(s => s.ExpiresUtc <= now).ExecuteDeleteAsync(ct);
        await sessions.Where(s => s.CodeUntil <= now).ExecuteUpdateAsync(set =>
            set.SetProperty(s => s.CodeHash, (string?)null).SetProperty(s => s.CodeUntil, (DateTime?)null), ct);
        var facts = await sessions.AsNoTracking().Where(s => s.UserId != null && s.ExpiresUtc > now)
            .Select(s => new
            {
                s.Id, done = s.Events.Select(e => e.Name).ToList(),
                connected = db.Devices.Where(d => d.ProviderUserId == s.UserId && d.LastConnectedAtUtc != null)
                    .Min(d => (DateTime?)d.CreatedAtUtc),
                completed = db.Subtasks.Where(t => t.AssignedProviderId == s.UserId && t.Status == SubtaskStatus.Completed)
                    .Min(t => t.CompletedAt),
                earned = db.Earnings.Where(e => e.ProviderUserId == s.UserId && e.Amount > 0 && e.Status != EarningStatus.Failed)
                    .Min(e => (DateTime?)e.CreatedAtUtc),
                payout = db.Settlements.Where(p => p.UserId == s.UserId && p.Status == SettlementStatus.Completed)
                    .Min(p => p.CompletedAtUtc),
                requested = db.Tasks.Where(t => t.UserId == s.UserId && t.Status == InfiniteGPU.Contracts.Models.TaskStatus.Completed)
                    .Min(t => t.CompletedAt)
            }).ToListAsync(ct);
        foreach (var fact in facts)
        {
            void Add(string name, DateTime? at)
            {
                if (at.HasValue && !fact.done.Contains(name))
                    db.AcquisitionEvents.Add(new() { SessionId = fact.Id, Name = name, OccurredUtc = at.Value });
            }
            Add("connected", fact.connected);
            Add("completed", fact.completed);
            Add("earned", fact.earned);
            Add("payout", fact.payout);
            Add("requested", fact.requested);
        }
        await db.SaveChangesAsync(ct);
    }

    internal async Task DeliverAsync(AppDbContext db, CancellationToken ct)
    {
        var settings = config.GetSection("Acquisition:Google");
        var account = settings["CustomerId"];
        if (account is not { Length: 10 } || !account.All(char.IsAsciiDigit))
            throw new InvalidOperationException("Set a Google Ads customer ID.");
        var actions = settings.GetSection("Actions").GetChildren()
            .Where(a => a.Key is "signup" or "connected" or "requested" or "download" or "launch" or "completed"
                && !string.IsNullOrEmpty(a.Value) && a.Value.All(char.IsAsciiDigit))
            .ToDictionary(a => a.Key, a => a.Value!);
        if (actions.Count == 0) return;
        var names = actions.Keys.ToArray();
        var now = DateTime.UtcNow;
        var pending = db.AcquisitionEvents.AsNoTracking()
            .Where(e => names.Contains(e.Name) && e.SubmittedUtc == null && e.Attempts < 12 &&
                (e.RetryUtc == null || e.RetryUtc <= now) && e.OccurredUtc <= now.AddMinutes(-5));
        var events = await pending.OrderBy(e => e.OccurredUtc).Take(100).ToListAsync(ct);
        if (events.Count == 0) return;
        using var client = clients.CreateClient("Acquisition");
        using var token = await client.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(
            new Dictionary<string, string> {
                ["client_id"] = settings["ClientId"]!, ["client_secret"] = settings["ClientSecret"]!,
                ["refresh_token"] = settings["RefreshToken"]!, ["grant_type"] = "refresh_token"
            }), ct);
        token.EnsureSuccessStatusCode();
        var access = await token.Content.ReadFromJsonAsync<JsonElement>(ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            access.GetProperty("access_token").GetString());
        foreach (var item in events)
        {
            var row = db.AcquisitionEvents.Where(e => e.Id == item.Id);
            var retry = DateTime.UtcNow.AddMinutes(Math.Min(720, 10 * (1 << item.Attempts)));
            // Claim against the original retry window, then acknowledge by ID. The claimed row
            // no longer matches the pending predicate once we have advanced its retry time.
            if (await pending.Where(e => e.Id == item.Id).ExecuteUpdateAsync(set => set.SetProperty(e => e.RetryUtc, retry)
                .SetProperty(e => e.Attempts, e => e.Attempts + 1), ct) != 1) continue;
            var touches = await db.AcquisitionSessions.Where(s => s.Id == item.SessionId && s.ExpiresUtc > DateTime.UtcNow)
                .SelectMany(s => s.Touchpoints).Where(t => t.ArrivedUtc <= item.OccurredUtc)
                .OrderByDescending(t => t.Id).Select(t => t.Parameters).ToListAsync(ct);
            var payload = Payload(account, actions[item.Name], item, touches);
            if (payload is null)
            {
                await row.ExecuteUpdateAsync(set => set.SetProperty(e => e.Attempts, 12), ct);
                continue;
            }
            using var response = await client.PostAsJsonAsync("https://datamanager.googleapis.com/v1/events:ingest", payload, ct);
            if (response.IsSuccessStatusCode)
                await row.ExecuteUpdateAsync(set => set.SetProperty(e => e.SubmittedUtc, DateTime.UtcNow), ct);
            else log.LogWarning("Google conversion submission returned HTTP {Status}.", (int)response.StatusCode);
        }
    }

    internal static object? Payload(string account, string action, AcquisitionEvent item, IEnumerable<string> touches)
    {
        foreach (var json in touches)
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
            var key = new[] { "gclid", "gbraid", "wbraid" }.FirstOrDefault(values.ContainsKey);
            if (key == null) continue;
            return new
            {
                destinations = new[] { new { operatingAccount = new { accountType = "GOOGLE_ADS", accountId = account },
                    productDestinationId = action } },
                consent = new { adUserData = "CONSENT_GRANTED", adPersonalization = "CONSENT_DENIED" },
                events = new[] { new {
                    eventTimestamp = DateTime.SpecifyKind(item.OccurredUtc, DateTimeKind.Utc),
                    eventSource = item.Name == "download" ? "WEB" : "APP", transactionId = item.Id.ToString("N"),
                    adIdentifiers = new Dictionary<string, string> { [key] = values[key] }
                } }
            };
        }
        return null;
    }
}
