using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class TextDecoding
{
    private sealed record Render(string ClassName, string Sha256, string ConfigSha256, int VocabSize,
        int MaxNewTokens, int[] TokenIds);
    private sealed record Control(int Version, Render Decode);
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };

    private static void Validate(TokenDecoder decoder, int[] ids)
    {
        if (!decoder.IsValid() || ids is not { Length: > 0 } || ids.Length > decoder.MaxNewTokens ||
            ids.Any(id => (uint)id >= (uint)decoder.VocabSize))
            throw new InvalidDataException("Expected token IDs in the decoder's vocabulary.");
    }

    /// <summary>Recheck staged bytes inside the isolated process before the native tokenizer opens them.</summary>
    internal static (string Directory, int[] Ids) ReadVerified(string directory)
    {
        var request = JsonSerializer.Deserialize<Control>(Read(Path.Combine(directory, "request.json"), 8192), Protocol);
        if (request is not { Version: 1, Decode: { } job }) throw Invalid();
        var decoder = new TokenDecoder(job.ClassName, job.Sha256, job.ConfigSha256, job.VocabSize, job.MaxNewTokens);
        Validate(decoder, job.TokenIds);
        var configPath = Subdirectory(directory, "snapshot");
        if (Directory.EnumerateFileSystemEntries(configPath).Count() != 1) throw Invalid();
        byte[] config = Read(Path.Combine(configPath, "config.json"), 4 << 20);
        if (Convert.ToHexStringLower(SHA256.HashData(config)) != decoder.ConfigSha256) throw Invalid();
        using var settings = CheckConfiguration(config, requiredType: true);
        var root = settings.RootElement;
        if (root.TryGetProperty("decoder", out var nested) && nested.ValueKind == JsonValueKind.Object)
            root = nested;
        if (root.TryGetProperty("vocab_size", out var size) && size.ValueKind != JsonValueKind.Null &&
            (!size.TryGetInt32(out int capacity) || job.TokenIds.Any(id => id >= capacity))) throw Invalid();

        var processor = Subdirectory(directory, "processor");
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long limit = Math.Min(32L << 20, new HubReadPolicy().MaxMetadataBytes - config.Length);
        foreach (var path in Directory.EnumerateFileSystemEntries(processor))
        {
            string file = Path.GetFileName(path);
            if (!ProcessorSnapshot.Accepts(file, InputProcessor.Text)) throw Invalid();
            var data = Read(path, limit);
            limit -= data.Length;
            files.Add(file, data);
        }
        var snapshot = new ProcessorSnapshot(files, InputProcessor.Text);
        if (snapshot.Sha256 != decoder.Sha256) throw Invalid();
        if (files.TryGetValue("tokenizer_config.json", out var metadata))
        {
            using var document = CheckConfiguration(metadata, requiredType: false);
            if (document.RootElement.TryGetProperty("tokenizer_class", out var name) &&
                name.ValueKind != JsonValueKind.Null && !MatchesClass(name.GetString(), decoder.ClassName)) throw Invalid();
        }
        return (processor, job.TokenIds);
    }

    // Some official configurations omit the Fast suffix of their installed tokenizer.
    // These are comparison values only. The name is never resolved to an executable type.
    private static bool MatchesClass(string? declared, string actual) =>
        declared == actual || declared is { Length: > 0 } &&
        (declared + "Fast" == actual || declared == actual + "Fast" ||
            declared is "PreTrainedTokenizerFast" && actual == "TokenizersBackend");

    private static JsonDocument CheckConfiguration(byte[] data, bool requiredType)
    {
        var json = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = json.RootElement;
        if (root.ValueKind == JsonValueKind.Object &&
            (!requiredType || root.TryGetProperty("model_type", out var type) && type.ValueKind == JsonValueKind.String) &&
            !root.EnumerateObject().Any(p => p.Name is "auto_map" or "custom_pipeline" or "custom_pipelines" or
                "trust_remote_code" or "custom_generate" && p.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False)))
            return json;
        json.Dispose();
        throw Invalid();
    }

    private static string Subdirectory(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw Invalid();
        return path;
    }

    private static byte[] Read(string path, long limit)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw Invalid();
        using var file = File.OpenRead(path);
        if (file.Length <= 0 || file.Length > limit) throw Invalid();
        byte[] data = GC.AllocateUninitializedArray<byte>((int)file.Length);
        file.ReadExactly(data);
        return data;
    }

    private static InvalidDataException Invalid() => new("Invalid pinned vocabulary or configuration.");
}
