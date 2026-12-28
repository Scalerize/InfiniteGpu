using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using System.Runtime.CompilerServices;

internal static class MobileAuthFrameTests
{
    private const string Api = ClientEndpoint.DesktopOrigin;
    private const string Test = "https://api.mobile.test";
    private const string App = "https://appassets.androidplatform.net";
    private const string Status = "/api/auth/recaptcha";
    private const string Frame = Status + "/frame";
    private const string Google = "https://www.google.com/recaptcha/";
    private const string Challenge = "https://recaptcha.google.com/recaptcha/";
    private const string Static = "https://www.gstatic.com/recaptcha/";
    private const string Script = Google + "api.js?render=test";

    internal static void Run()
    {
        var clock = new TestClock();
        var offline = new MobileAuthFrame(null, clock);
        Check(offline.FrameSource == "'none'");
        Check(!offline.Allows("GET", Api + Frame, false, false));
        Check(!offline.Allows("GET", Script, false, false));

        foreach (string api in new[] { Api, Test })
        {
            Check(ClientEndpoint.AllowsWebRequest(api, "GET", api + Status));
            Check(ClientEndpoint.AllowsWebRequest(api, "OPTIONS", api + Status));
            Check(!ClientEndpoint.AllowsWebRequest(api, "POST", api + Status));
            Check(!ClientEndpoint.AllowsWebRequest(api, "GET", api + Status + "?foo=bar"));
            var policy = new MobileAuthFrame(api, clock);
            Check(policy.FrameSource == api + Frame);
            foreach (string path in new[] { Frame, Frame + "/", Frame + "#fragment", Frame + "?x=1",
                Frame.ToUpperInvariant(), Status + "/%66rame", Status + "/alias/../frame", Status + "%2Fframe" })
            {
                Check(!ClientEndpoint.AllowsWebRequest(api, "GET", api + path));
                Check(!ClientEndpoint.AllowsWebRequest(api, "POST", api + path));
                if (path != Frame) Check(!policy.Allows("GET", api + path, false, false));
            }
            Check(!policy.Allows("GET", api + Frame, true, true));
            Check(!policy.Allows("GET", api + Frame, true, false));
            Check(!policy.Allows("POST", api + Frame, false, false));
            Check(!policy.Allows("GET", api + Frame, false, false, [new("Sec-Fetch-Dest", "empty")]));
            Check(!policy.Allows("GET", api + Frame, false, false, [new("aUthOriZation", "blocked")]));
            Check(!policy.Allows("GET", Script, false, false));
            Check(policy.Allows("GET", api + Frame, false, true));
            Check(!policy.Allows("GET", Script, false, false));
            Check(policy.Allows("GET", api + Frame, false, false, [new("Sec-Fetch-Dest", "iframe")]));
            Check(policy.Allows("GET", Script, false, false) == (api == Api));
        }

        var connected = new MobileAuthFrame(Api, clock);
        Check(connected.Allows("GET", Api + Frame, false, false));
        Check(connected.Allows("GET", Static + "releases/abc/recaptcha__fr.js", false, false));
        Check(connected.Allows("GET", Google + "api2/anchor?site=test", false, true));
        Check(connected.Allows("GET", Challenge + "api2/bframe", false, true));
        Check(connected.Allows("POST", Google + "api2/reload", false, false, [new("Origin", Api)]));
        Check(connected.Allows("OPTIONS", Google + "api2/reload", false, false));
        Check(!connected.Allows("GET", Static + "asset.js", false, true));
        Check(!connected.Allows("GET", Static + "asset.js", false, false, [new("Sec-Fetch-Dest", "iframe")]));
        Check(!connected.Allows("POST", Static + "asset.js", false, false));
        Check(!connected.Allows("GET", Script, true, false));
        Check(!connected.Allows("GET", Script, false, false, [new("Origin", App)]));
        foreach (string header in new[] { "Authorization", "proxy-authorization", "X-InfiniteGPU-Recaptcha" })
            Check(!connected.Allows("GET", Script, false, false, [new(header, "blocked")]));
        foreach (string denied in new[] { Test + Frame, App + Frame, Api + "/api/auth/login",
            "https://www.google.com.invalid/recaptcha/api.js", "https://www.google.com:444/recaptcha/api.js",
            "https://www.google.com@invalid.test/recaptcha/api.js", "http://www.google.com/recaptcha/api.js",
            "https://www.google.com/recaptcha-other/", "https://www.google.com/", "https://policies.google.com/terms",
            Google + "../other", Google + "%2e%2e/other", Google + "api2%2Fsample", Google + "abc\\sample" })
            Check(!connected.Allows("GET", denied, false, false));

        clock.Advance(11);
        Check(connected.Allows("GET", Script, false, false));
        Check(!new MobileAuthFrame(Api, clock).Allows("GET", Script, false, false));
        clock.Advance(1);
        Check(!connected.Allows("GET", Script, false, false));
        Check(connected.Allows("GET", Api + Frame, false, false));
        Check(connected.Allows("GET", Script, false, false));

        var origin = new BridgeOrigin(new Uri(App));
        Check(origin.Accepts(new BridgeFrame(App, App + "/auth/login", true)));
        foreach (string source in new[] { App, Api, Api + Frame, Google, Static, Challenge })
            Check(!origin.Accepts(new BridgeFrame(source, App + "/auth/login", false)));
        Check(!origin.Accepts(new BridgeFrame(Api, App + "/auth/login", true)));
        CheckFinance(connected);
        Console.WriteLine("PASS Android challenge profiles, exact API frame, main-frame bridge, CSP sources, " +
            "credential isolation, allowed resources and timeout. No network access.");
    }

    private static void CheckFinance(MobileAuthFrame active)
    {
        var version = new Version(2, 0, 0, 0);
        var phone = BridgeContract.Phone(DeviceOperatingSystem.Android, version);
        var desktop = BridgeContract.Windows(version, true);
        Check(!phone.Allows("OpenStripeConnect", BridgeDirection.Method));
        Check(desktop.Allows("OpenStripeConnect", BridgeDirection.Method));
        string destination = "https://connect.stripe.com/setup/test";
        Check(BridgeOrigin.StripeDestination(destination)?.AbsoluteUri == destination);
        Check(BridgeOrigin.StripeDestination(Script) == null);
        Check(BridgeOrigin.StripeDestination("https://connect.stripe.com.invalid/setup") == null);
        Check(BridgeOrigin.StripeDestination("https://connect.stripe.com@invalid.test/setup") == null);
        foreach (string external in new[] { destination, "https://checkout.stripe.com/pay/test" })
        {
            Check(!active.Allows("GET", external, false, true));
            Check(!active.Allows("GET", external, true, true));
            Check(!active.Allows("GET", external, false, false));
        }
        foreach (string path in new[] { "connect", "topup", "settlement", "topup/1/confirm" })
        {
            Check(!ClientEndpoint.AllowsWebRequest(Api, "POST", Api + "/api/finance/" + path));
            Check(!active.Allows("POST", Api + "/api/finance/" + path, false, false));
        }
        Check(ClientEndpoint.AllowsWebRequest(Api, "GET", Api + "/api/finance/summary"));
        Check(ClientEndpoint.AllowsWebRequest(Api, "GET", Api + "/api/finance/ledger"));
        Console.WriteLine("PASS Stripe Connect Windows destination, phone redirects denied, " +
            "four financial mutations blocked and balance and ledger readable during the challenge.");
    }

    private sealed class TestClock : TimeProvider
    {
        private long _time;
        public override long GetTimestamp() => _time;
        public void Advance(long seconds) => _time += seconds * TimestampFrequency;
    }

    private static void Check(bool allowed, [CallerLineNumber] int line = 0)
    {
        if (!allowed) throw new InvalidDataException($"Android challenge policy failed at line {line}.");
    }
}
