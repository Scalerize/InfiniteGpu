using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private const string StartRegistration = "/api/auth/register";
    private const string ConfirmAddress = StartRegistration + "/confirm";

    private async Task<Guid> ReadTicketAsync(HttpResponseMessage response)
    {
        Require(response.StatusCode == HttpStatusCode.Accepted && response.Headers.CacheControl?.NoStore == true);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(_ct);
        Require(body.EnumerateObject().Count() == 2 && body.GetProperty("resendSeconds").GetInt32() == 60);
        var id = body.GetProperty("challengeId").GetGuid();
        Require(id != Guid.Empty);
        return id;
    }

    private async Task<HttpResponseMessage> RegisterMailboxAsync(HttpClient client, Mailbox mail, string email, object account)
    {
        using var start = await client.PostAsJsonAsync(StartRegistration, account, _ct);
        var challengeId = await ReadTicketAsync(start);
        return await client.PostAsJsonAsync(ConfirmAddress, new { account, challengeId, code = mail.Code(email) }, _ct);
    }

    private async Task<string> VerifiedAccountAsync(HttpClient client, Mailbox mail, TestClock clock,
        NewsletterLogs logs, string email, string password)
    {
        var account = new RegisterCommand("ownerA", email, password);
        foreach (var address in new[]
        {
            "test@example.com", "A@EXAMPLE.ORG", "a@Sub.Example.NET", "x@EXAMPLE。com", "y@例.example.com",
            "x@host.localhost", "a@infinite.invalid", "a@b.test", "abc@invalid", "a@b..com", "a..b@domain.org",
            "a@a.com\r\n", "a@127.0.0.1", "x@b.123", "a@-x.org", "x@domain.org.", "a@x.org,b@y.org"
        })
        {
            using var invalid = await client.PostAsJsonAsync(StartRegistration, account with { Email = address }, _ct);
            Require(invalid.StatusCode == HttpStatusCode.BadRequest);
        }
        Require(mail.Registrations == 0);
        Require(EmailAddressPolicy.TryNormalize("alex+tag@notexample.com", out var real) && real == "alex+tag@notexample.com");
        Require(EmailAddressPolicy.TryNormalize("me@bücher.de", out var idn) && idn == "me@xn--bcher-kva.de");
        using (var missing = await client.PostAsJsonAsync(ConfirmAddress,
            new { challengeId = Guid.NewGuid(), code = "123456" }, _ct))
            Require(missing.StatusCode == HttpStatusCode.BadRequest);

        Task<HttpResponseMessage[]> SubmitTwice() =>
            Task.WhenAll(new[] { email, email.ToUpperInvariant() }.Select(value =>
                client.PostAsJsonAsync(StartRegistration, account with { Email = value }, _ct)));

        mail.Reject = true;
        var firstRequests = await SubmitTwice();
        try
        {
            Require(firstRequests.Count(item => item.StatusCode == HttpStatusCode.ServiceUnavailable) == 1);
            Require(firstRequests.Count(item => item.StatusCode == HttpStatusCode.TooManyRequests) == 1);
        }
        finally { foreach (var response in firstRequests) response.Dispose(); }
        mail.Reject = false;
        clock.Advance(61);
        var submissions = await SubmitTwice();
        Guid first;
        try
        {
            Require(submissions.Count(item => item.StatusCode == HttpStatusCode.TooManyRequests) == 1);
            first = await ReadTicketAsync(submissions.Single(item => item.StatusCode == HttpStatusCode.Accepted));
        }
        finally { foreach (var response in submissions) response.Dispose(); }
        var original = mail.Code(email);
        Require(mail.Registrations == 1);
        await using var db = database.Open();
        var normalized = email.ToUpperInvariant();
        Require(!await AuthQueries.EmailTaken(db, normalized, _ct));
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized));
        var stored = Present(await AuthQueries.ChallengeCode(db, digest, _ct));
        Require(stored.Length > 6 && stored.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(original)) < 0);

        async Task Reject(ConfirmRegistration attempt)
        {
            using var response = await client.PostAsJsonAsync(ConfirmAddress, attempt, _ct);
            Require(response.StatusCode == HttpStatusCode.BadRequest && response.Headers.CacheControl?.NoStore == true);
        }

        async Task<ConfirmRegistration> Resend()
        {
            clock.Advance(61);
            using var response = await client.PostAsJsonAsync(StartRegistration, account, _ct);
            return new(account, await ReadTicketAsync(response), mail.Code(email));
        }

        var proof = new ConfirmRegistration(account, first, original);
        await Reject(proof with { Code = "12A456" });
        await Reject(proof with { Account = account with { Email = "other@fixtures.scalerize.fr" } });
        await Reject(proof with { Account = account with { SubscribeToNewsletter = true } });
        await Reject(proof with { Account = account with { UserName = "ownerB" } });
        var expired = await Resend();
        await Reject(proof);
        clock.Advance(600);
        await Reject(expired);
        var blocked = await Resend();
        var wrong = blocked.Code == "000000" ? "999999" : "000000";
        for (int i = 0; i < 5; i++) await Reject(blocked with { Code = wrong });
        await Reject(blocked);
        Require(!await AuthQueries.EmailTaken(db, normalized, _ct));
        var valid = await Resend();
        var confirms = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            client.PostAsJsonAsync(ConfirmAddress, valid, _ct)));
        string initial;
        try
        {
            Require(confirms.Count(item => item.StatusCode == HttpStatusCode.BadRequest) == 1);
            var registered = confirms.Single(item => item.StatusCode == HttpStatusCode.OK);
            Require(registered.Headers.CacheControl?.NoStore == true);
            initial = await FieldAsync(registered, "token");
        }
        finally { foreach (var response in confirms) response.Dispose(); }
        await Reject(valid);
        Require(await AuthQueries.Reservation(db, digest, _ct) is null);
        Require(await AuthQueries.Credential(db, normalized, _ct) is { EmailConfirmed: true });
        var duplicate = await Resend();
        await Reject(duplicate);
        Require(await AuthQueries.Reservation(db, digest, _ct) is null);
        Require(logs.Entries.Any(e => e.Id == 7330));
        Require(logs.Entries.All(e => !e.Message.Contains(email, StringComparison.OrdinalIgnoreCase) &&
            !e.Message.Contains(password) && !e.Message.Contains(initial) &&
            !e.Message.Contains(original) && !e.Message.Contains(valid.Code)));
        Console.WriteLine("PASS verified mailbox, invalid and reserved domains, one delivery, timeout boundary, attempt cap, " +
            "atomic concurrent confirmation, existing email, one use, safe logs and simulated mail outage.");
        return initial;
    }
}
