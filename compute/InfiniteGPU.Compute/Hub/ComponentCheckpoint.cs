using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>A trusted state-dictionary adapter. Names belong to a component, while offsets
/// and lengths continue to describe the immutable source file, including for strided views.</summary>
internal sealed record ComponentState(string Role, Func<string, string> Parameter, string? Anchor = null,
    Func<string, long, ProjectionRange[]?>? Split = null);

internal sealed class ComponentCheckpoint(string stem, params ComponentState[] states)
{
    internal static ComponentCheckpoint Language(string prefix) => new("text_encoder",
        new ComponentState("text_encoder", key => key.StartsWith(prefix, StringComparison.Ordinal)
            ? key[prefix.Length..] : "unused." + key));

    internal const int MaxDescriptionBytes = 64 << 10;

    internal static T Read<T>(JsonElement source) where T : class =>
        source.Deserialize<T>(Encoding) ?? throw new NotSupportedException(TensorProgram.Incomplete);
    internal static readonly JsonSerializerOptions Encoding = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal PipelineFile Part(PipelineFile file, int ordinal, int count)
    {
        if (count < 1 || count > 99999 || (uint)ordinal >= count || !IsState(file.Remote) && !Gguf(file.Remote))
            throw new InvalidDataException(TensorProgram.Incomplete);
        string suffix = Extension(file.Remote);
        return file with
        {
            Name = FormattableString.Invariant($"{stem}.model-{ordinal + 1:00000}-of-{count:00000}{suffix}"),
            Checkpoint = this
        };
    }

    internal static bool IsState(string name) =>
        name.EndsWith(".safetensors", StringComparison.Ordinal) ||
        name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".pth", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase);

    internal static bool Gguf(string name) => name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

    private static string Extension(string remote) => Gguf(remote) ? ".gguf" :
        remote.EndsWith(".safetensors", StringComparison.Ordinal) ? ".safetensors" : ".bin";

    internal bool IsValid(PipelineFile file)
    {
        if (!IsState(file.Remote) && !Gguf(file.Remote) ||
            !file.Name.StartsWith(stem + ".model-", StringComparison.Ordinal)) return false;
        string suffix = Extension(file.Remote);
        return (file.CheckpointHeader == null || suffix == ".bin") && file.Name.EndsWith(suffix, StringComparison.Ordinal);
    }

    internal WeightSlice[] Bind(WeightSlice[] weights)
    {
        ComponentState? selected = null;
        foreach (var state in states)
        {
            if (state.Anchor != null && !weights.Any(w => w.Name == state.Anchor)) continue;
            if (selected != null) throw new NotSupportedException("A checkpoint matches multiple component roles.");
            selected = state;
        }
        if (selected == null) throw new NotSupportedException("A required model component is missing or incompatible.");
        List<WeightSlice>? output = selected.Split == null ? null : new(weights.Length);
        for (int i = 0; i < weights.Length; ++i)
        {
            var entry = weights[i];
            string key = selected.Parameter(entry.Name);
            string name = selected.Role.Length == 0 ? key : selected.Role + "." + key;
            if (selected.Split?.Invoke(name, entry.Dimensions.FirstOrDefault()) is not { } parts)
            {
                weights[i] = entry with { Name = name };
                output?.Add(weights[i]);
                continue;
            }
            if (entry.SourceLayout != null || entry.Ggml != null || entry.DType is not ("F32" or "F16" or "BF16") &&
                !(entry.DType == "U8" && entry.Dimensions.Length == 1 && entry.Length == entry.Dimensions[0]))
                throw new NotSupportedException("A joined projection must use contiguous rows or a flat byte stream.");
            long consumed = 0;
            foreach (var part in parts)
            {
                if (part.Start != consumed) throw new InvalidDataException("A joined projection has overlapping rows.");
                var (offset, length, dimensions) = part.Slice(entry.Offset, entry.Length, entry.Dimensions);
                output!.Add(entry with { Name = part.Name, Offset = offset, Length = length, Dimensions = dimensions,
                    PreviousPayloadEnd = consumed == 0 ? entry.PreviousPayloadEnd : offset });
                consumed += part.Rows;
            }
            if (consumed != entry.Dimensions[0]) throw new InvalidDataException("Incomplete projection mapping.");
        }
        return output?.ToArray() ?? weights;
    }

    internal static PipelineFile Describe<T>(string name, T description) where T : class
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(description, Encoding);
        if (bytes.Length > MaxDescriptionBytes) throw new InvalidDataException("Component description is too large.");
        return new(name, name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)))
        {
            Content = bytes, Embedded = true
        };
    }
}
