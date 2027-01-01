using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;

internal static class PhoneCapabilityTests
{
    internal static void Run()
    {
        CheckCapabilities();
        MobileAuthFrameTests.Run();
        AndroidExecutionTargetsTests.Run();
        PhoneProviderTests.CheckExternalPower();
        for (int mask = 0; mask < 16; mask++)
        {
            bool accepted = PhoneResources.CanShareNetwork(wifi: (mask & 1) != 0, cellular: (mask & 2) != 0,
                validated: (mask & 4) != 0, unmetered: (mask & 8) != 0);
            if (accepted != (mask == 0b1101)) throw new InvalidDataException("Incorrect Android transport eligibility.");
        }
        foreach (string service in new[] { ClientEndpoint.DesktopOrigin, "https://client.infinitegpu.test" })
            CheckRequests(service);
        Console.WriteLine("PASS 64 Android feature combinations, 16 network combinations, creation and wallet restrictions, Studio and existing tasks.");
    }

    private static void CheckCapabilities()
    {
        var version = new Version(2, 0, 0, 0);
        for (int mask = 0; mask < 64; mask++)
        {
            var features = (MobileFeatures)mask;
            var phone = BridgeContract.Phone(DeviceOperatingSystem.Android, version, features);
            if (phone.NativeUpdates || phone.BackgroundUpdates || phone.PythonDelegationVersion != null ||
                phone.PythonGradients || phone.NativeFileSave != features.HasFlag(MobileFeatures.FileSave))
                throw new InvalidDataException("Unexpected desktop capability on Android.");
            foreach (var member in BridgeContract.Members)
            {
                bool expected = member.Name switch
                {
                    "tools:list" or "tools:manage" or "tools:search" or "tools:run" or "tools:cancel" => features.HasFlag(MobileFeatures.Tools),
                    "files:save" or "files:cancel" or "files:progress" => features.HasFlag(MobileFeatures.FileSave),
                    "provider:getSharing" or "provider:setSharing" => features.HasFlag(MobileFeatures.Sharing),
                    "hardware:getMetrics" => features.HasFlag(MobileFeatures.HardwareMetrics),
                    "runtime:parseOnnxModel" or "runtime:importOnnx" or "runtime:importMediaGraph" =>
                        features.HasFlag(MobileFeatures.ModelEditing),
                    "runtime:decodeText" => features.HasFlag(MobileFeatures.TextDecoding),
                    "app:getVersion" or "auth:getSession" or "auth:setToken" or "device:getIdentifier" or
                    "runtime:getState" or "frontend:ready" or "frontend:requestRuntimeState" or "runtime:cancelImport" or
                    "error:retry" or "error:close" or "app:changeTheme" or "desktop:runtimeState" or "app:resume" => true,
                    _ => false
                };
                if (phone.BridgeMethods.Contains(member.Name) != (expected && member.Direction == BridgeDirection.Method) ||
                    Enum.GetValues<BridgeDirection>().Any(d => phone.Allows(member.Name, d) != (expected && d == member.Direction)))
                    throw new InvalidDataException($"Android bridge permission mismatch for {member.Name}.");
            }
        }
    }

    private static void CheckRequests(string service)
    {
        static void AssertBridge(bool valid, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
        {
            if (!valid) throw new InvalidDataException($"Android WebView policy failed at line {line}.");
        }
        foreach (string read in new[] { "/api/finance/summary", "/api/finance/ledger?cursor=a%2FB" })
        {
            AssertBridge(ClientEndpoint.AllowsWebRequest(service, "GET", service + read));
            AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", service + read));
        }
        foreach (string denied in new[] { "/api/finance/connect", "/api/finance/topup", "/api/finance/settlement",
            "/api/finance/topup/1/confirm", "/api/Finance/connect", "/api/%66inance/settlement", "/api//finance/settlement",
            "/api%2Ffinance/settlement", "/api/finance/summary/../connect", "/api/finance/checkout", ".invalid/api/tasks" })
            AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", service + denied));
        foreach (string prefix in new[] { "/api/", "/api/personal/", "/api/mixed/" })
        {
            foreach (string route in new[] { "model-runs", "tasks/create", "tasks/language", "tasks/region" })
            {
                AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", service + prefix + route));
                AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", service + prefix + route.ToUpperInvariant() + "/?a=b"));
            }
            AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST", service + prefix + "model-runs/quote"));
            AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST", service + prefix + "tasks/region-close"));
        }
        foreach (string route in new[] { "studios", "request-templates" })
        {
            var url = service + "/api/" + route;
            AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", url));
            AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", url + "/?copy=1"));
            AssertBridge(ClientEndpoint.AllowsWebRequest(service, "GET", url));
            AssertBridge(ClientEndpoint.AllowsWebRequest(service, "PATCH", url + "/" + Guid.NewGuid().ToString("D")));
        }
        AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", service + "/api/%73tudios"));
        AssertBridge(!ClientEndpoint.AllowsWebRequest(service, "POST", service + "/api/MIXED/tasks%2Flanguage"));
        AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST", service + $"/api/tasks/{Guid.NewGuid():D}/cancel"));
        AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST", service + $"/api/request-templates/{Guid.NewGuid():D}/publish"));
        AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST", service + $"/api/studios/{Guid.NewGuid():D}/conversations"));
        AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST",
            service + $"/api/studios/{Guid.NewGuid():D}/conversations/{Guid.NewGuid():D}/turns"));
        AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST", service + "/api/account/deletion-requests"));
        AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST",
            service + $"/api/studios/{Guid.NewGuid():D}/conversations/{Guid.NewGuid():D}/turns/{Guid.NewGuid():D}/report"));
        AssertBridge(ClientEndpoint.AllowsWebRequest(service, "POST", service + "/taskhub/negotiate?negotiateVersion=1"));
    }
}
