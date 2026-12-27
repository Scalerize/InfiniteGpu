using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>The role must agree across the model, tokenizer and special-token
/// descriptions. The tokenizer still owns normalization and tokenization.</summary>
public sealed record EncoderMask(string Text, int? Id)
{
    internal static string Default(string modelType) =>
        TextEncoderGeometry.UsesPaddedPositions(modelType) ? "<mask>" : "[MASK]";

    internal static EncoderMask? Resolve(string modelType, JsonElement? token, JsonElement? index,
        byte[]? settings, byte[]? specials)
    {
        string? text = null;
        int? id = null;
        if (!Merge(token, index)) return null;
        foreach (var bytes in new[] { settings, specials })
        {
            if (bytes == null) continue;
            using var json = TokenMetadata.Parse(bytes)!;
            var root = json.RootElement;
            if (!Merge(TokenMetadata.Property(root, "mask_token"), TokenMetadata.Property(root, "mask_token_id")))
                return null;
        }
        return new(text ?? Default(modelType), id);

        bool Merge(JsonElement? value, JsonElement? position)
        {
            if (value is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } name)
            {
                if (name.ValueKind == JsonValueKind.Object) name = TokenMetadata.Property(name, "content");
                if (name.ValueKind != JsonValueKind.String || name.GetString() is not { Length: > 0 } marker ||
                    text != null && text != marker) return false;
                text = marker;
            }
            if (position is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } number)
            {
                if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out int n) || n < 0 ||
                    id.HasValue && id.Value != n) return false;
                id = n;
            }
            return true;
        }
    }

    public static EncoderMask Load(string modelType, JsonElement? token, JsonElement? index, string directory,
        int remaining, CancellationToken ct)
    {
        return Resolve(modelType, token, index, Read("tokenizer_config.json"), Read("special_tokens_map.json"))
            ?? throw new InvalidDataException(TensorProgram.MissingMask);

        byte[]? Read(string name)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) return null;
            using var file = File.OpenRead(path);
            if (file.Length > remaining) throw new InvalidDataException("Tokenizer settings exceed the metadata limit.");
            var bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
            remaining -= bytes.Length;
            file.ReadExactly(bytes);
            return bytes;
        }
    }
}
