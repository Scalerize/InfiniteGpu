using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.WebViewTests;

internal sealed class SmokeFailure(string message) : Exception(message);

internal sealed class Evidence
{
    internal bool Tools { get; init; }
    public bool Preview { get; init; }
    internal string Origin => Preview ? "http://127.0.0.1:43873" : OfflineSite.Origin;
    internal string Entry => Tools ? Origin + ToolsScenario.Route : OfflineSite.Start;
    public string? Runtime { get; set; }
    public string? Desktop { get; set; }
    internal string? ClientPath { get; init; }
    internal List<WanExchange>? Runs { get; init; }
    public List<string> PythonDestinations { get; } = [];
    public string? ClientSha256 { get; set; }
    public bool ProfileRemoved { get; set; }
    public string? Failure { get; private set; }
    public SortedDictionary<string, string> Sha256 { get; } = new(StringComparer.Ordinal);
    public List<string> Methods { get; } = [];
    public SortedSet<string> Routes { get; } = new();
    public List<string> Inspections { get; } = [];
    public List<CatalogResult> Catalog { get; } = [];
    public List<Observation> Accessibility { get; } = [];
    public int DomFocusChecks { get; set; }
    public List<string> Checks { get; } = [];

    public void Measure(string name, byte[] bytes)
    {
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (Sha256.TryGetValue(name, out string? previous) && previous != digest)
            throw new SmokeFailure("A served file changed during the test.");
        Sha256[name] = digest;
    }

    public void Pass(string name)
    {
        Checks.Add(name);
        Console.WriteLine($"PASS {name}");
    }

    public void Fail(string reason) => Failure ??= reason;

    public void Save(bool catalog)
    {
        string output = Tools ? ToolsScenario.Output : "artifacts/engine-v2/webview";
        string report = Tools ? "tools" : Runs != null ? "wan-report" : catalog ? "catalog" : "selector";
        if (ClientPath != null && Version.TryParse(Desktop, out var version))
        {
            // Dispatch verifies the request against the report next to it.
            if (Runs != null) output = Path.Combine(output, version.ToString());
            else report += "-" + version;
        }
        Directory.CreateDirectory(output);
        if (Runs != null && Failure == null)
        {
            const string file = "wan-request.json";
            byte[] requests = JsonSerializer.SerializeToUtf8Bytes(Runs, JsonSerializerOptions.Web);
            Measure(file, requests);
            File.WriteAllBytes(Path.Combine(output, file), requests);
        }
        report += ".json";
        File.WriteAllText(Path.Combine(output, report), JsonSerializer.Serialize(this,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        Console.WriteLine(Failure == null ? $"PASS WebView2 {Runtime}" : $"FAIL {Failure}");
    }
}

// Report only the tested accessible controls. No page dumps, tokens, request bodies or user-entered values.
internal sealed record Observation(string Check, string Role, string Name, bool Focused,
    bool? Expanded, bool? Selected, bool? Pressed);

internal sealed record CatalogResult(string Repository, int Attempts, int Status, string? Revision,
    string[] Operations, string[] Diagnostics);
