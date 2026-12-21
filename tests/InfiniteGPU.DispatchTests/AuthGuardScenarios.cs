using System.Net;
using InfiniteGPU.Backend.Features.Auth;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed class LocalEmailHandler : HttpMessageHandler
    {
        public int Received { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri!.AbsoluteUri == "https://api.eu.mailgun.net/v3/example.invalid/messages");
            Require(request.Method == HttpMethod.Post && request.Headers.Authorization?.Scheme == "Basic");
            Received++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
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
        MailgunEmailSender Sender(string url) => new(client, Options.Create(new MailgunOptions
        {
            Domain = "example.invalid", BaseUrl = url, ApiKey = Guid.NewGuid().ToString()
        }), NullLogger<MailgunEmailSender>.Instance);
        const string recipient = "synthetic@example.invalid";
        await ThrowsAsync<InvalidOperationException>(() =>
            Sender("https://api.mailgun.net.bad.invalid/v3").SendAsync(recipient, "test", "synthetic", cancellationToken: _ct));
        Require(local.Received == 0);
        await Sender("https://api.eu.mailgun.net/v3").SendAsync(recipient, "test", "synthetic", cancellationToken: _ct);
        Require(local.Received == 1);
        Console.WriteLine("OK bounded credential admission, reset deduplication and simulated Mailgun host restrictions.");
    }
}
