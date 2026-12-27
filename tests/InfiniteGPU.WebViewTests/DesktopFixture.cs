using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.WebViewTests;

internal sealed class DesktopFixture(CoreWebView2 core, Evidence proof)
{
    internal TaskCompletionSource Aborted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task InstallAsync()
    {
        string Read(string resource)
        {
            using var stream = typeof(DesktopFixture).Assembly.GetManifestResourceStream(resource)!;
            using var text = new StreamReader(stream);
            return text.ReadToEnd();
        }

        string current = XDocument.Load("desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop/InfiniteGPU.Desktop.csproj")
            .Descendants("AssemblyVersion").Single().Value;
        string bridge;
        if (proof.ClientPath != null)
        {
            // Read only the managed constant and identity. Do not load the
            // assembly, start the desktop, or use its profile or credentials.
            var client = PublishedClient.Read(proof.ClientPath);
            proof.Desktop = client.Version.ToString();
            proof.ClientSha256 = client.Digest;
            var target = Version.Parse(current);
            if (client.Version > target) throw new SmokeFailure("The supplied client is newer than the bundle.");
            if (client.Version < target) proof.UpdateTarget = current;
            bridge = client.Bridge;
        }
        else
        {
            proof.Desktop = current;
            const string marker = "private const string BridgeBootstrapScript = \"\"\"";
            string service = Read("DesktopBridge.cs");
            int begin = service.IndexOf(marker, StringComparison.Ordinal);
            int end = begin < 0 ? -1 : service.IndexOf("\"\"\";", begin + marker.Length, StringComparison.Ordinal);
            if (end < 0) throw new SmokeFailure("The DesktopBridge bootstrap format changed.");
            bridge = service[(begin + marker.Length)..end];
        }
        proof.Measure("DesktopBridge", Encoding.UTF8.GetBytes(bridge));
        core.WebMessageReceived += Receive;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            $"if (window === window.top && location.origin === '{OfflineSite.Origin}') {{\n{bridge}\n{Read("Offline.js")}\n}}");
    }

    private void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (args.Source != OfflineSite.Start || core.Source != OfflineSite.Start)
                throw new SmokeFailure("Unexpected bridge origin.");
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var call = document.RootElement;
            string name = call.GetProperty("name").GetString()!;
            switch (call.GetProperty("type").GetString())
            {
                case "fixture" when name == "inspectAborted":
                    Aborted.TrySetResult();
                    return;
                case "event" when name == "app:changeTheme":
                    proof.Methods.Add(name);
                    return;
                case "method":
                    break;
                default:
                    throw new SmokeFailure("Unexpected bridge message or page error.");
            }
            object payload = name switch
            {
                "device:getIdentifier" => new { identifier = "local-desktop" },
                "app:getVersion" => new { version = proof.Desktop, nativeUpdates = true, nativeFileSave = true, backgroundUpdates = true },
                "updates:status" => new { phase = "idle", sequence = 0 },
                "updates:start" when proof.UpdateTarget is { } target && !proof.Methods.Contains(name) =>
                    new { phase = "ready", sequence = 1, version = target },
                "auth:setToken" when call.GetProperty("payload").GetProperty("token").GetString() == "offline-selector" => true,
                "provider:getSharing" => new
                {
                    generation = 1, signedIn = true, configured = true, enabled = false, direct = false,
                    connected = false, completedLastHour = 0, ramGiB = 4, cacheGiB = 32, threads = 2,
                    accelerators = true, minimumGrossHourly = 0, capacity = new { ramGiB = 8, cacheGiB = 84, threads = 7 }
                },
                "hardware:getMetrics" => new { metricsVersion = 2, timestamp = DateTime.UtcNow, cpuCores = 8, memoryTotalGb = 16 },
                _ => throw new SmokeFailure("Unexpected desktop method.")
            };
            proof.Methods.Add(name);
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "methodResponse", requestId = call.GetProperty("requestId").GetString(), status = "success", payload
            }));
        }
        catch (Exception error)
        {
            proof.Fail(error is SmokeFailure ? error.Message : "Invalid desktop message.");
        }
    }
}

internal sealed record PublishedClient(Version Version, string Digest, string Bridge)
{
    internal static PublishedClient Read(string path)
    {
        using var stream = File.OpenRead(path);
        string digest = Convert.ToHexStringLower(SHA256.HashData(stream));
        stream.Position = 0;
        using var dll = new PEReader(stream);
        var metadata = dll.GetMetadataReader();
        var assembly = metadata.GetAssemblyDefinition();
        if (metadata.GetString(assembly.Name) != "InfiniteGPU.Desktop")
            throw new SmokeFailure("Expected a published InfiniteGPU.Desktop.dll.");
        var host = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
            .Single(t => metadata.GetString(t.Name) == "WebViewCommunicationService");
        var field = host.GetFields().Select(metadata.GetFieldDefinition)
            .Single(f => metadata.GetString(f.Name) == "BridgeBootstrapScript");
        var constant = metadata.GetConstant(field.GetDefaultValue());
        if (constant.TypeCode != ConstantTypeCode.String)
            throw new SmokeFailure("Expected the bridge source as a string constant.");
        var reader = metadata.GetBlobReader(constant.Value);
        return new(assembly.Version, digest, reader.ReadUTF16(reader.Length));
    }
}
