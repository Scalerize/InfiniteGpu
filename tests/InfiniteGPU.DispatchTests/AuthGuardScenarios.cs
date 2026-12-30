using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Auth;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class LocalEmailHandler : HttpMessageHandler
    {
        public const string ApiKey = "test-resend-key";
        public const string Sender = "InfiniteGPU <no-reply@example.invalid>";
        public const string Recipient = "synthetic@example.invalid";
        public int Received { get; private set; }
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri!.AbsoluteUri == "https://api.resend.com/emails");
            Require(request.Method == HttpMethod.Post && request.Headers.Authorization?.Scheme == "Bearer" &&
                request.Headers.Authorization.Parameter == ApiKey);
            var email = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Require(email.GetProperty("from").GetString() == Sender &&
                email.GetProperty("to").EnumerateArray().Single().GetString() == Recipient &&
                email.GetProperty("subject").GetString() == "test" &&
                email.GetProperty("text").GetString() == "synthetic");
            if (StatusCode == HttpStatusCode.OK) Require(!email.TryGetProperty("html", out _));
            else Require(email.GetProperty("html").GetString() == "<p>synthetic</p>");
            Received++;
            return new HttpResponseMessage(StatusCode);
        }
    }

    private async Task AuthGuardsAsync(IConfiguration config)
    {
        static AuthOptions OptionsFrom(IConfiguration source)
        {
            using var provider = new ServiceCollection().AddSingleton(source).AddAuthHandlers().BuildServiceProvider();
            return provider.GetRequiredService<IOptions<AuthOptions>>().Value;
        }
        var options = OptionsFrom(database.Settings);
        Require(options.AttemptsPerMinute == 20 && OptionsFrom(config).AttemptsPerMinute == 80);
        Require(ResetDelivery.Accepts("infinitegpu://reset-password"));
        Require(ResetDelivery.Accepts("https://app.example.invalid/reset-password"));
        Require(!ResetDelivery.Accepts("http://app.example.invalid/reset-password"));
        Require(!ResetDelivery.Accepts("https://app.example.invalid/reset-password?token=unexpected"));
        Require(!ResetDelivery.Accepts("infinitegpu://@reset-password"));
        Require(!ResetDelivery.Accepts("https://@app.example.invalid/reset-password"));
        Require(!ResetDelivery.Accepts("https://user@app.example.invalid/reset-password"));
        try
        {
            OptionsFrom(new ConfigurationBuilder().Build());
            throw new InvalidDataException("Missing auth section was accepted.");
        }
        catch (OptionsValidationException) { }
        var clock = new TestClock();
        options.MaxConcurrentChecks = 1;
        options.AttemptsPerMinute = 2;
        options.ResetQueueCapacity = 1;
        var gate = new AuthAdmission(Options.Create(options), clock);
        Require(gate.TryEnter(IPAddress.Loopback));
        Require(!gate.TryEnter(IPAddress.IPv6Loopback));
        gate.Exit();
        Require(gate.TryEnter(IPAddress.Loopback));
        gate.Exit();
        Require(!gate.TryEnter(IPAddress.Loopback));
        clock.Advance(61);
        Require(gate.TryEnter(IPAddress.Loopback));
        gate.Exit();
        Require(gate.TryQueue("FIRST@EXAMPLE.INVALID") && gate.TryQueue("FIRST@EXAMPLE.INVALID"));
        Require(!gate.TryQueue("SECOND@EXAMPLE.INVALID"));
        await using var messages = gate.PendingAsync(_ct).GetAsyncEnumerator();
        Require(await messages.MoveNextAsync() && messages.Current == "FIRST@EXAMPLE.INVALID");
        clock.Advance(options.ResetCooldownSeconds + 1);
        Require(gate.TryQueue("FIRST@EXAMPLE.INVALID"));

        var local = new LocalEmailHandler();
        using var client = new HttpClient(local);
        var settings = new ResendEmailOptions { From = LocalEmailHandler.Sender };
        var sender = new ResendEmailSender(client, Options.Create(settings), NullLogger<ResendEmailSender>.Instance);
        const string recipient = LocalEmailHandler.Recipient;
        await ThrowsAsync<InvalidOperationException>(() =>
            sender.SendAsync(recipient, "test", "synthetic", cancellationToken: _ct));
        Require(local.Received == 0);
        settings.ApiKey = LocalEmailHandler.ApiKey;
        await sender.SendAsync(recipient, "test", "synthetic", cancellationToken: _ct);
        Require(local.Received == 1);
        local.StatusCode = HttpStatusCode.Forbidden;
        await ThrowsAsync<HttpRequestException>(() => sender.SendAsync(recipient, "test", "synthetic", "<p>synthetic</p>", _ct));
        Require(local.Received == 2);
        Console.WriteLine("OK bounded credential admission, reset deduplication and simulated Resend delivery.");
    }
}
