using System.Text.Json;

namespace InfiniteGPU.Compute.Hub;

/// <summary>A component physically present in a pinned model folder. Neither the
/// library nor the class is an instruction to download or execute code.</summary>
public sealed record LibraryComponent(string Name, string Library, string ClassName);

internal sealed partial record LibraryIndex(string File, byte[] Bytes, LibraryComponent[] Components)
{
    internal const string Modular = "modular_model_index.json";
    internal const string Standard = "model_index.json";

    private static bool Identifier(string? id) =>
        id is { Length: > 0 and <= 96 } && char.IsAsciiLetter(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static bool SafeName(string? key) =>
        Identifier(key) && key!.ToUpperInvariant() is not ("AUX" or "NUL" or "CON" or "PRN") &&
        !(key.Length == 4 && char.IsAsciiDigit(key[3]) &&
            (key.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) || key.StartsWith("COM", StringComparison.OrdinalIgnoreCase)));

    internal static LibraryIndex Read(string file, byte[] bytes)
    {
        using var description = JsonDocument.Parse(bytes);
        var root = description.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !Class("_class_name") || file == Modular && !Class("_blocks_class_name") ||
            root.TryGetProperty("custom_pipeline", out var custom) && custom.ValueKind != JsonValueKind.Null ||
            root.TryGetProperty("auto_map", out var auto) && auto.ValueKind != JsonValueKind.Null)
            throw new NotSupportedException("A trusted library pipeline is required.");

        var components = new Dictionary<string, LibraryComponent>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in root.EnumerateObject())
        {
            var value = member.Value;
            if (!SafeName(member.Name) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is not (2 or 3) ||
                value[0].ValueKind != JsonValueKind.String || value[1].ValueKind != JsonValueKind.String ||
                value[0].GetString() is not ("transformers" or "diffusers") || !Identifier(value[1].GetString()) ||
                value.GetArrayLength() == 3 && !LocalSpec(member.Name, value)) continue;
            if (!components.TryAdd(member.Name, new(member.Name, value[0].GetString()!, value[1].GetString()!)))
                throw new InvalidDataException("A pipeline component is declared twice.");
        }
        return new(file, bytes, components.Values.ToArray());

        bool Class(string key) => root.TryGetProperty(key, out var item) &&
            item.ValueKind == JsonValueKind.String && Identifier(item.GetString());
    }

    private static bool LocalSpec(string key, JsonElement declaration)
    {
        var spec = declaration[2];
        if (spec.ValueKind != JsonValueKind.Object) return false;
        foreach (var pair in spec.EnumerateObject())
        {
            var v = pair.Value;
            if (pair.Name == "type_hint")
            {
                if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 2 ||
                    !JsonElement.DeepEquals(declaration[0], v[0]) || !JsonElement.DeepEquals(declaration[1], v[1])) return false;
            }
            else if (pair.Name is not ("repo" or "pretrained_model_name_or_path" or "subfolder" or "variant" or "revision") ||
                     v.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                     pair.Name == "subfolder" && v.ValueKind != JsonValueKind.Null && v.GetString() != key)
                return false;
        }
        return true;
    }
}

public sealed partial class HubClient
{
    private async Task<LibraryIndex?> ReadLibraryIndexAsync(HubLocation location, PublicRepository manifest,
        HubReadPolicy policy, CancellationToken ct)
    {
        var file = manifest.Files.FirstOrDefault(f => f.Remote == LibraryIndex.Modular)
            ?? manifest.Files.FirstOrDefault(f => f.Remote == LibraryIndex.Standard);
        if (file == null) return null;
        if (file.Bytes > 1 << 20) throw new InvalidDataException("The component index exceeds the metadata limit.");
        var data = await ReadDescriptionAsync(location.Resolve(manifest.Revision, file.Remote), file, policy, ct);
        return LibraryIndex.Read(file.Remote, data);
    }
}
