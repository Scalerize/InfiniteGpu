using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace InfiniteGPU.WebViewTests;

internal sealed record Exchange(string Repository, JsonElement Request, int Status, JsonElement Response)
{
    internal string Model => Request.GetProperty("model").GetString()!;
    internal string Code => Response.GetProperty("code").GetString()!;

    internal static Exchange Parse(string line)
    {
        if (line.Length > 1_048_576) throw new SmokeFailure("Oversized catalog entry.");
        var row = JsonElement.Parse(line, CatalogReplay.Options);
        if (row.EnumerateObject().Count() != 4) throw new SmokeFailure("Unexpected catalog envelope.");
        var entry = new Exchange(row.GetProperty("repository").GetString()!, row.GetProperty("request"),
            row.GetProperty("status").GetInt32(), row.GetProperty("response"));
        if (!Regex.IsMatch(entry.Repository, @"\A[A-Za-z0-9._-]{1,192}/[A-Za-z0-9._-]{1,192}\z") ||
            entry.Model.Length > 384 || (entry.Model != entry.Repository &&
            !entry.Model.StartsWith(entry.Repository + "/", StringComparison.Ordinal)) ||
            entry.Request.EnumerateObject().Any(p => p.Name is not ("model" or "revision" or "pipeline" or
                "source" or "componentPins" or "adapter" or "studio")))
            throw new SmokeFailure("Invalid inspection request in catalog.");
        if (entry.Status == 200)
        {
            if (entry.Response.GetProperty("model").GetString() != entry.Model ||
                !Regex.IsMatch(entry.Response.GetProperty("revision").GetString()!, @"\A[a-f0-9]{40}\z"))
                throw new SmokeFailure("Catalog response is not a pinned signature for its request.");
        }
        else if (entry.Status != 422 || !Regex.IsMatch(entry.Code, @"\A[a-z0-9_]{1,64}\z") ||
            string.IsNullOrWhiteSpace(entry.Response.GetProperty("error").GetString()))
            throw new SmokeFailure("Catalog response is not an inspection result or a diagnostic.");
        return entry;
    }
}

/// <summary>In-process replay of the exact API exchanges exported by CatalogReplayScenarios.</summary>
internal sealed class CatalogReplay
{
    internal static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };
    private readonly Exchange[] exchanges;
    internal JsonElement Limits { get; }
    internal IReadOnlyList<Exchange[]> Cases { get; }
    internal int Consumed { get; private set; }

    private CatalogReplay(Exchange[] exchanges, JsonElement limits)
    {
        this.exchanges = exchanges;
        Limits = limits;
        Cases = exchanges.GroupBy(x => x.Repository, StringComparer.Ordinal).Select(group => group.ToArray()).ToArray();
        if (Cases.Count == 0 || !Cases.SelectMany(group => group).SequenceEqual(exchanges) ||
            Cases.Any(group => group[0].Repository != group[0].Model || group.SkipLast(1).Any(x => x.Status != 422)))
            throw new SmokeFailure("Each repository requires a contiguous inspection sequence starting at its root.");
    }

    internal static CatalogReplay Load(string directory, Evidence proof)
    {
        string Read(string name)
        {
            var file = new FileInfo(Path.Combine(directory, name));
            if (!file.Exists || file.Length is < 2 or > 16 * 1024 * 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new SmokeFailure($"Missing, oversized or linked {name}.");
            byte[] data = File.ReadAllBytes(file.FullName);
            proof.Measure(name, data);
            return new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF');
        }

        var limits = JsonElement.Parse(Read("webview-limits.json"), Options);
        if (limits.GetProperty("pipelines").GetProperty("maxStages").GetInt32() <= 0)
            throw new SmokeFailure("Invalid task limits.");
        var lines = Read("webview-inspect.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length > 2048) throw new SmokeFailure("Too many catalog entries.");
        return new CatalogReplay(lines.Select(Exchange.Parse).ToArray(), limits);
    }

    internal Exchange Match(JsonElement actual)
    {
        if (Consumed >= exchanges.Length) throw new SmokeFailure("Unexpected extra inspection.");
        var expected = exchanges[Consumed];
        if (!EquivalentRequest(expected.Request, actual))
            throw new SmokeFailure($"Inspection request differs from the local API at exchange {Consumed + 1}.");
        ++Consumed;
        return expected;
    }

    internal static bool EquivalentRequest(JsonElement recorded, JsonElement actual)
    {
        // The API test serializer sends null for absent options, the browser omits them.
        // Component names and pin values (including an empty string) must match exactly.
        if (actual.ValueKind != JsonValueKind.Object) return false;
        int present = 0;
        foreach (var item in recorded.EnumerateObject())
        {
            if (item.Value.ValueKind == JsonValueKind.Null) continue;
            ++present;
            if (!actual.TryGetProperty(item.Name, out var value)) return false;
            if (item.Name == "adapter" ? !EquivalentRequest(item.Value, value) : !JsonElement.DeepEquals(item.Value, value))
                return false;
        }
        return actual.EnumerateObject().Count(p => p.Value.ValueKind != JsonValueKind.Null) == present;
    }
}
