using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Newsletter.Application;
using InfiniteGPU.Backend.Features.Newsletter.Infrastructure;
using InfiniteGPU.Backend.Features.Newsletter.Web;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string SubscribePath = "/api/newsletter/subscribe";
    private const string SimulatedKey = "re_SimulatedNotARealApiKey";
    private static readonly Guid MailingSegment = Guid.NewGuid();
    private sealed record RegistrationSnapshot(int Attempts, DateTime? Consent, DateTime? Completed, DateTime? Due,
        Guid? Initial, Guid? Lease);

    private static readonly Func<AppDbContext, string, CancellationToken, Task<RegistrationSnapshot?>> Registration =
        EF.CompileAsyncQuery((AppDbContext db, string email, CancellationToken ct) =>
            db.NewsletterRegistrations.Where(row => row.User.Email == email)
                .Select(row => new RegistrationSnapshot(row.Attempts, row.ConsentUtc, row.SucceededUtc,
                    row.NextAttemptUtc, row.InitialContactId, row.LeaseId)).SingleOrDefault());

    public async Task NewsletterAsync()
    {
        var gateway = new FakeGateway();
        Require(new NewsletterOptions().IsValid());
        Require(!new NewsletterOptions { ApiKey = SimulatedKey }.IsValid());
        Require(!new NewsletterOptions { SegmentId = MailingSegment }.IsValid());
        Require(!new NewsletterOptions { SegmentId = MailingSegment, ApiKey = "re_a\nb" }.IsValid());

        await using (var disabled = await StartHostAsync(gateway, false))
        {
            using var client = HostClient(disabled);
            using var response = await client.PostAsJsonAsync(SubscribePath, new { email = "off@fixtures.scalerize.fr" }, _ct);
            Require(response.StatusCode == HttpStatusCode.ServiceUnavailable);
            var mailbox = (Mailbox)disabled.Services.GetRequiredService<IEmailSender>();
            using var account = await RegisterMailboxAsync(client, mailbox, "off@fixtures.scalerize.fr",
                new { email = "off@fixtures.scalerize.fr", password = NewPassword(), userName = "disabled" });
            Require(account.IsSuccessStatusCode);
            await using var db = database.Open();
            Require(await Registration(db, "off@fixtures.scalerize.fr", _ct) == null);
            await disabled.StopAsync(_ct);
        }

        var log = new NewsletterLogs();
        var resend = new AudienceStub();
        await using var app = await StartHostAsync(gateway, true, configure: cfg =>
        {
            cfg["Newsletter:ApiKey"] = SimulatedKey;
            cfg["Newsletter:SegmentId"] = MailingSegment.ToString();
            cfg["Newsletter:PollSeconds"] = "1";
            cfg["Newsletter:TimeoutSeconds"] = "2";
            cfg["Newsletter:RequestsPerMinute"] = "32";
            cfg["Auth:AttemptsPerMinute"] = "32";
        }, replace: services =>
        {
            services.AddHttpClient(NewsletterEndpoints.Client).ConfigurePrimaryHttpMessageHandler(() => resend);
            services.AddSingleton<ILoggerProvider>(log);
        });
        using var http = HostClient(app);

        async Task Post(string email, HttpStatusCode expected = HttpStatusCode.NoContent, string origin = Metrics)
        {
            using var response = await HostRequestAsync(http, SubscribePath, null, new { email }, origin);
            Require(response.StatusCode == expected, $"Unexpected subscription HTTP {response.StatusCode}, expected {expected}");
            if (origin == Metrics)
                Require(response.Headers.GetValues("Access-Control-Allow-Origin").Single() == Metrics);
            else Require(!response.Headers.Contains("Access-Control-Allow-Origin"));
            if (expected == HttpStatusCode.NoContent)
                Require(response.Headers.CacheControl?.NoStore == true && (await response.Content.ReadAsByteArrayAsync(_ct)).Length == 0);
        }

        using (var preflight = new HttpRequestMessage(HttpMethod.Options, SubscribePath))
        {
            preflight.Headers.Add("Origin", Metrics);
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type");
            using var cors = await http.SendAsync(preflight, _ct);
            Require(cors.StatusCode == HttpStatusCode.NoContent);
            Require(cors.Headers.GetValues("Access-Control-Allow-Origin").Single() == Metrics);
            Require(!cors.Headers.Contains("Access-Control-Allow-Credentials"));
        }

        await Post("private@fixtures.scalerize.fr", HttpStatusCode.Forbidden, Untrusted);
        foreach (var invalid in new[] { "person@example.com", "test@sub.Example.NET", "a@invalid.test", "bad", "a@b", "abc@bad..com", "a@x.org,b@x.org", "Name <a@example.org>", "a\nb@x.org" })
            await Post(invalid, HttpStatusCode.BadRequest);
        using (var extra = await http.PostAsJsonAsync(SubscribePath, new { email = "a@x.org", unsubscribed = false }, _ct))
            Require(extra.StatusCode == HttpStatusCode.BadRequest);
        using (var large = await http.PostAsJsonAsync(SubscribePath, new { email = new string('a', 3000) }, _ct))
            Require(large.StatusCode == HttpStatusCode.RequestEntityTooLarge);
        Require(resend.Calls.IsEmpty);

        const string address = "private+landing@fixtures.scalerize.fr";
        await Task.WhenAll(Post("  " + address + "  "), Post(address));
        Require(resend.People.TryGetValue(address, out var first) && !first.Unsubscribed);
        Require(resend.Calls.Count(c => c == "create") == 1 && resend.Calls.Count(c => c == "add") == 1);
        resend.Unsubscribe(address);
        await Post(address);
        Require(resend.People[address].Unsubscribed && resend.Calls.Last() == "get");

        await Post("error@fixtures.scalerize.fr", HttpStatusCode.ServiceUnavailable);
        await Post("limit@fixtures.scalerize.fr", HttpStatusCode.TooManyRequests);
        await Post("reject@fixtures.scalerize.fr", HttpStatusCode.BadRequest);
        await Post("timeout@fixtures.scalerize.fr", HttpStatusCode.ServiceUnavailable);
        await Post("broken@fixtures.scalerize.fr", HttpStatusCode.ServiceUnavailable);
        await Post("wrong404@fixtures.scalerize.fr", HttpStatusCode.ServiceUnavailable);
        await Post("disconnected@fixtures.scalerize.fr", HttpStatusCode.ServiceUnavailable);
        Require(resend.People.Count == 1);

        var mailboxOn = (Mailbox)app.Services.GetRequiredService<IEmailSender>();
        var password = NewPassword();
        async Task Register(string name, bool optIn, bool accepted = true)
        {
            var email = name + "@fixtures.scalerize.fr";
            using var response = await RegisterMailboxAsync(http, mailboxOn, email,
                new { email, password, userName = name, subscribeToNewsletter = optIn });
            if (!accepted) Require(response.StatusCode == HttpStatusCode.BadRequest);
            else Require(response.IsSuccessStatusCode && (await FieldAsync(response, "token")).Length > 16);
        }

        async Task<RegistrationSnapshot> WaitFor(string name, Func<RegistrationSnapshot, bool> predicate)
        {
            await using var db = database.Open();
            for (var i = 0; i < 200; i++)
            {
                var current = await Registration(db, name + "@fixtures.scalerize.fr", _ct);
                if (current != null && predicate(current)) return current;
                await Task.Delay(50, _ct);
            }
            throw new InvalidOperationException($"Registration state timeout in {name}.");
        }

        // Registration must complete even while Resend is waiting for a response.
        await Register("queued", true);
        await resend.InFlight.Task.WaitAsync(TimeSpan.FromSeconds(4), _ct);
        var leased = await WaitFor("queued", r => r.Lease != null);
        Require(leased.Consent != null && leased.Completed == null && leased.Attempts == 1);
        resend.Release.TrySetResult();
        var retry = await WaitFor("queued", r => r is { Attempts: 1, Lease: null, Due: not null });
        Require(retry.Completed == null && retry.Initial == null);
        var sent = await WaitFor("queued", r => r.Completed != null);
        Require(sent is { Consent: not null, Due: null, Initial: null, Lease: null, Attempts: 2 });
        Require(!resend.People["queued@fixtures.scalerize.fr"].Unsubscribed);

        await Register("passive", false);
        var inactive = await WaitFor("passive", r => r.Completed != null);
        const string passive = "passive@fixtures.scalerize.fr";
        Require(inactive is { Consent: null, Due: null, Initial: not null, Attempts: 1 });
        Require(inactive.Initial == resend.People[passive].Id && resend.People[passive].Unsubscribed);
        var count = resend.Calls.Count;
        await Register("passive", true, false);
        using (var login = await http.PostAsJsonAsync("/api/auth/login", new { email = passive, password }, _ct))
            Require(login.IsSuccessStatusCode);
        Require(resend.Calls.Count == count);
        await Task.WhenAll(Post(passive), Post(passive));
        var active = await WaitFor("passive", r => r.Completed != null && r.Consent != null);
        Require(active.Initial == null && !resend.People[passive].Unsubscribed);
        Require(resend.Calls.Count(c => c == "patch") == 1);
        resend.Unsubscribe(passive);
        await Post(passive);
        Require(resend.People[passive].Unsubscribed && resend.Calls.Count(c => c == "patch") == 1);

        resend.Unsubscribe("former@fixtures.scalerize.fr");
        await Register("former", true);
        var former = await WaitFor("former", r => r.Completed != null);
        Require(former.Initial == null && resend.People["former@fixtures.scalerize.fr"].Unsubscribed);

        var sql = database.Sql.Statements;
        var due = sql.First(statement => statement.Contains("TOP(1)") && statement.Contains("NewsletterRegistrations"));
        Require(due.Contains("ORDER BY") && due.Contains("NextAttemptUtc") && due.Contains("[UserId]") &&
            due.Contains("IsActive") && due.Contains("[Email]") && !due.Contains("PasswordHash"));
        var actualPlan = sql.Where(s => s.Contains("NewsletterRegistrations") && SqlTrace.IsUpdate(s)).ToArray();
        Require(actualPlan.Any(s => s.Contains("LeaseId") && s.Contains("Attempts")) &&
            actualPlan.Any(s => s.Contains("ConsentUtc") && s.Contains("InitialContactId")));

        // A separate client address gets its own quota. Trusted forwarding is configured on the local host.
        for (var i = 0; i < 33; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, SubscribePath) { Content = JsonContent.Create(new { email = "bad" }) };
            request.Headers.Add("X-Forwarded-For", "192.0.2.41");
            request.Headers.Add("X-Forwarded-Proto", "https");
            using var result = await http.SendAsync(request, _ct);
            Require(result.StatusCode == (i == 32 ? HttpStatusCode.TooManyRequests : HttpStatusCode.BadRequest));
        }
        await app.StopAsync(_ct);
        Require(log.Entries.Any(e => e.Id == 4610 && e.Message.Contains("Timeout")) &&
            log.Entries.Any(e => e.Id == 7382 && e.Level == LogLevel.Warning) && log.Entries.Any(e => e.Id == 7381));
        Require(!log.Entries.Any(e => e.Message.Contains("@fixtures.scalerize.fr") || e.Message.Contains("%40fixtures.scalerize.fr") ||
            e.Message.Contains(SimulatedKey) || e.Message.Contains(password) || e.Message.Contains("api.resend.com/contacts")));
        Console.WriteLine("PASS Resend landing, origin/body/quota, registration + SQL retries, opt-in, unsubscribe, no PII in logs.");
    }

    private sealed class NewsletterLogs : ILoggerProvider, ILogger
    {
        internal readonly ConcurrentQueue<(int Id, LogLevel Level, string Message)> Entries = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
            => Entries.Enqueue((id.Id, level, format(state, error) + error?.ToString()));
        public void Dispose() { }
    }

    private sealed class AudienceStub : HttpMessageHandler
    {
        internal sealed record Person(Guid Id, bool Unsubscribed);
        internal readonly ConcurrentDictionary<string, Person> People = new(StringComparer.OrdinalIgnoreCase);
        internal readonly ConcurrentQueue<string> Calls = new();
        internal readonly TaskCompletionSource InFlight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Unsubscribe(string email) => People.AddOrUpdate(email, _ => new(Guid.NewGuid(), true),
            (_, current) => current with { Unsubscribed = true });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = Present(request.RequestUri);
            Require(uri.Scheme == "https" && uri.Host == "api.resend.com" && uri.Query == "");
            Require(request.Headers.Authorization is { Scheme: "Bearer", Parameter: SimulatedKey });
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            Require(parts[0] == "contacts");
            if (request.Method == HttpMethod.Get)
            {
                Calls.Enqueue("get");
                Require(parts.Length == 2 && parts[1].Contains("%40"));
                var email = Uri.UnescapeDataString(parts[1]);
                if (email.Contains('+')) Require(parts[1].Contains("%2B"));
                switch (email.Split('@')[0])
                {
                    case "error": return new(HttpStatusCode.BadGateway);
                    case "limit": return new(HttpStatusCode.TooManyRequests);
                    case "reject": return new(HttpStatusCode.UnprocessableEntity);
                    case "timeout": await Task.Delay(Timeout.InfiniteTimeSpan, ct); break;
                    case "broken": return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = Guid.NewGuid() }) };
                    case "wrong404": return new(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { name = "other" }) };
                    case "disconnected": throw new HttpRequestException("private-failure@fixtures.scalerize.fr");
                    case "queued" when InFlight.TrySetResult():
                        await Release.Task.WaitAsync(ct);
                        return new(HttpStatusCode.BadGateway);
                }
                return People.TryGetValue(email, out var contact)
                    ? new(HttpStatusCode.OK) { Content = JsonContent.Create(contact) }
                    : new(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { name = "not_found" }) };
            }

            if (request.Method == HttpMethod.Post && parts.Length == 1)
            {
                Calls.Enqueue("create");
                var body = await Present(request.Content).ReadFromJsonAsync<JsonElement>(ct);
                var segments = body.GetProperty("segments");
                Require(segments.GetArrayLength() == 1 && segments[0].GetProperty("id").GetGuid() == MailingSegment);
                var person = new Person(Guid.NewGuid(), body.GetProperty("unsubscribed").GetBoolean());
                Require(People.TryAdd(Present(body.GetProperty("email").GetString()), person));
                return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { id = person.Id }) };
            }
            var owner = People.Single(p => p.Value.Id == Guid.Parse(parts[1]));
            if (request.Method == HttpMethod.Patch)
            {
                Calls.Enqueue("patch");
                Require(parts.Length == 2 && owner.Value.Unsubscribed);
                var body = await Present(request.Content).ReadFromJsonAsync<JsonElement>(ct);
                Require(!body.GetProperty("unsubscribed").GetBoolean() && body.EnumerateObject().Count() == 1);
                People[owner.Key] = owner.Value with { Unsubscribed = false };
            }
            else
            {
                Calls.Enqueue("add");
                Require(request.Method == HttpMethod.Post && parts.Length == 4 && parts[2] == "segments"
                    && Guid.Parse(parts[3]) == MailingSegment && !owner.Value.Unsubscribed);
            }
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { id = owner.Value.Id, audienceId = MailingSegment }) };
        }
    }
}
