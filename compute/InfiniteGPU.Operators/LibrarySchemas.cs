using System.Collections.Frozen;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Operators;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LibrarySchema))]
internal sealed partial class LibrarySchemaJson : JsonSerializerContext;

public interface ILibrarySchemas
{
    LibrarySchema? Onnx(OperatorKey key);
    LibrarySchema? Aten(string version, string operation);
}

/// <summary>Generated from the pinned upstream libraries. Only signatures used by a program are materialized.</summary>
public sealed class LibrarySchemas : ILibrarySchemas
{
    private readonly record struct Identity(string Domain, string Name, string Overload);
    private sealed class Entry(JsonElement json)
    {
        private LibrarySchema? _schema;
        public int Version { get; } = json.GetProperty("since") is { ValueKind: JsonValueKind.Number } since
            ? since.GetInt32() : 0;
        public LibrarySchema Schema => LazyInitializer.EnsureInitialized(ref _schema,
            () => json.Deserialize(LibrarySchemaJson.Default.LibrarySchema) ?? throw Invalid());
    }

    private readonly FrozenDictionary<Identity, Entry[]> _index;
    public string TorchVersion { get; }
    public string OnnxVersion { get; }
    public int LatestStandardOpset { get; }
    public static LibrarySchemas Standard { get; } = new();

    /// <summary>For offline inventory. Runtime admission only materializes the signatures it needs.</summary>
    public IEnumerable<LibrarySchema> EnumerateSignatures() =>
        _index.Values.SelectMany(entries => entries, (_, entry) => entry.Schema);

    private LibrarySchemas()
    {
        using var resource = typeof(LibrarySchemas).Assembly.GetManifestResourceStream("InfiniteGPU.Compute.OperatorSchemas")
            ?? throw Invalid();
        using var archive = new GZipStream(resource, CompressionMode.Decompress);
        // Keep the compact UTF-8 table for the lifetime of the shared immutable index.
        using var stream = new MemoryStream();
        archive.CopyTo(stream);
        var root = JsonDocument.Parse(stream.GetBuffer().AsMemory(0, checked((int)stream.Length))).RootElement;
        if (root.GetProperty("version").GetInt32() != 1) throw Invalid();
        var sources = root.GetProperty("sources");
        TorchVersion = Field(sources, "torch").Split('+')[0];
        OnnxVersion = Field(sources, "onnx");
        _index = root.GetProperty("operators").EnumerateArray()
            .GroupBy(item => new Identity(Field(item, "domain"), Field(item, "name"), Field(item, "overload")))
            .ToFrozenDictionary(g => g.Key, g => g.Select(x => new Entry(x)).OrderByDescending(x => x.Version).ToArray());
        LatestStandardOpset = _index.Where(entry => entry.Key.Domain.Length == 0)
            .Max(entry => entry.Value[0].Version);
    }

    public LibrarySchema? Onnx(OperatorKey key)
    {
        if (_index.TryGetValue(new(key.Domain, key.Name, ""), out var candidates))
            foreach (var candidate in candidates)
                if (candidate.Version > 0 && candidate.Version <= key.Version)
                    return candidate.Schema;
        return null;
    }

    public LibrarySchema? Aten(string version, string operation)
    {
        int suffix = version.IndexOf('+');
        if (!operation.StartsWith("aten.", StringComparison.Ordinal) ||
            !version.AsSpan(0, suffix >= 0 ? suffix : version.Length).SequenceEqual(TorchVersion))
            return null;
        int split = operation.IndexOf('.', 5);
        var name = split == -1 ? operation[5..] : operation[5..split];
        var overload = split == -1 ? "" : operation[(split + 1)..];
        if (overload == "default") overload = "";
        return _index.TryGetValue(new("aten", name, overload), out var entries) && entries is [{ Version: 0 } entry]
            ? entry.Schema : null;
    }

    private static string Field(JsonElement item, string name) => item.GetProperty(name).GetString() ?? throw Invalid();
    private static InvalidDataException Invalid() => new("Invalid built-in operator schema table.");
}
