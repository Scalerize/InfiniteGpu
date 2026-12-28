using System.Diagnostics;
using System.Net;
using System.Text;
using InfiniteGPU.Backend.Features.Auth.Recaptcha;
using InfiniteGPU.Backend.Shared.Options;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task RecaptchaChecksAsync(IConfiguration config, CaptchaStub google)
    {
        static RecaptchaOptions Settings(IConfiguration configuration)
        {
            using var provider = new ServiceCollection().AddSingleton(configuration)
                .Configure<FrontendOptions>(o => o.AllowedOrigins = [DesktopParent, FrontendOptions.AndroidOrigin])
                .AddRecaptcha().BuildServiceProvider();
            return provider.GetRequiredService<IOptions<RecaptchaOptions>>().Value;
        }
        Require(!Settings(new ConfigurationBuilder().Build()).Enabled);
        foreach (var (name, value) in new[] { ("SecretKey", ""), ("SiteKey", ""), ("Hostname", "*.test"),
                     ("Hostname", "https://auth.integration.test"), ("Hostname", "desktop.integration.test"),
                     ("MinimumScore", "1.1"), ("TimeoutSeconds", "0"), ("Enabled", "false") })
        {
            var invalid = new ConfigurationBuilder().AddConfiguration(config)
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Recaptcha:" + name] = value }).Build();
            try { Settings(invalid); throw new InvalidDataException("Invalid reCAPTCHA settings accepted."); }
            catch (OptionsValidationException) { }
        }
        Console.WriteLine("PASS reCAPTCHA disabled by default and incomplete, contradictory or unsafe options rejected.");
        var clock = new TestClock();
        var now = clock.GetUtcNow();
        using var verifier = new RecaptchaVerifier(Options.Create(Settings(config)), google, clock);
        Task<RecaptchaDecision> Login(string? proof) => verifier.VerifyAsync(proof, RecaptchaAction.Login, _ct);
        foreach (string? token in new[] { null, "", "a b", "a,b", new string('x', 8193) })
            Require(await Login(token) == RecaptchaDecision.Reject);
        Require(google.Calls == 0);
        async Task Expect(Task<HttpResponseMessage> response, RecaptchaDecision expected = RecaptchaDecision.Reject)
        {
            google.Reply = _ => response;
            Require(await Login(NewProof()) == expected);
        }
        await Expect(CaptchaReply(now, success: false));
        await Expect(CaptchaReply(now, action: "Login"));
        await Expect(CaptchaReply(now, host: FrameHost + ".other.test"));
        await Expect(CaptchaReply(now, host: "appassets.androidplatform.net"));
        await Expect(CaptchaReply(now.AddMinutes(-2)));
        await Expect(CaptchaReply(now.AddSeconds(1)));
        await Expect(CaptchaReply(now, score: null));
        await Expect(CaptchaReply(now, score: 0.499));
        await Expect(CaptchaReply(now, score: 1.01));
        await Expect(CaptchaReply(now.AddMinutes(-2).AddTicks(1)), RecaptchaDecision.Allow);
        await Expect(CaptchaReply(now, score: 1), RecaptchaDecision.Allow);
        Console.WriteLine("PASS reCAPTCHA success, exact action, host, age, inclusive score threshold and boundary cases.");
        static Task<HttpResponseMessage> Json(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        await Expect(Json("""{"success":false,"error-codes":["timeout-or-duplicate"]}"""));
        await Expect(Json("""{"success":true,"score":0.9,"error-codes":["Over free quota."]}"""), RecaptchaDecision.Unavailable);
        await Expect(Json("""{"success":true,"success":false}"""), RecaptchaDecision.Unavailable);
        await Expect(Json("invalid"), RecaptchaDecision.Unavailable);
        await Expect(Json(new string(' ', 16385)), RecaptchaDecision.Unavailable);
        await Expect(Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)), RecaptchaDecision.Unavailable);
        google.Reply = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new UnreachableException();
        };
        Require(await Login(NewProof()) == RecaptchaDecision.Unavailable);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await ThrowsAsync<OperationCanceledException>(() => verifier.VerifyAsync(NewProof(), RecaptchaAction.Login, cancel.Token));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        google.Reply = async ct =>
        {
            await release.Task.WaitAsync(ct);
            return await CaptchaReply(now);
        };
        var shared = NewProof();
        var pair = new[] { Login(shared), Login(shared) };
        release.SetResult();
        var decisions = await Task.WhenAll(pair);
        Require(decisions.Count(x => x == RecaptchaDecision.Allow) == 1 &&
            decisions.Count(x => x == RecaptchaDecision.Reject) == 1 && await Login(shared) == RecaptchaDecision.Reject);
        Console.WriteLine("PASS reCAPTCHA replay, concurrent proofs, quota, cancellation, timeout, malformed, oversized and redirect checks.");
    }
}
