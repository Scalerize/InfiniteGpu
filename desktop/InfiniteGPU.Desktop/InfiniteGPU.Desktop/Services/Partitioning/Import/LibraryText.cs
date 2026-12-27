using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record ProcessedText(string ClassName, int Length, bool Truncated, TokenDecoder? Decoder = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TextGeneration(int MaxNewTokens)
{
    internal bool IsValid() => MaxNewTokens is >= 1 and <= 128;
}

/// <summary>Text stays in the isolated preparation step. Only the matching
/// tensor values are returned to the task form, separately from the graph.</summary>
internal sealed record LibraryText(string Text, string? TextPair = null, int MaxLength = 512,
    TextGeneration? Generation = null)
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Result(string ClassName, string Sha256, int Length, [property: JsonRequired] bool Truncated,
        Dictionary<string, long[]> Tokens);

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Text) || Text.Contains('\0') ||
            TextPair != null && (string.IsNullOrWhiteSpace(TextPair) || TextPair.Contains('\0')) ||
            MaxLength is < 1 or > 4096 ||
            Generation != null && (!Generation.IsValid() || TextPair != null) ||
            Encoding.UTF8.GetByteCount(Text) + (long)Encoding.UTF8.GetByteCount(TextPair ?? "") > 65536)
            throw Invalid();
    }

    internal (IReadOnlyDictionary<string, long[]> Tokens, ProcessedText Report) Inputs(
        CheckpointSnapshot snapshot, CaptureManifest manifest, JsonElement? output)
    {
        Validate();
        if (output?.Deserialize<Result>(JsonSerializerOptions.Web) is not { Tokens: { } tokens } result ||
            !ProcessorBinding.Matches(InputProcessor.Text, snapshot, manifest, result.ClassName, result.Sha256) ||
            (manifest.Capture?.Generation?.MaxNewTokens != Generation?.MaxNewTokens) ||
            result.Length < 1 || result.Length > MaxLength ||
            !manifest.Dimensions.TryGetValue("sequence", out var range) ||
            result.Length < range.Min || result.Length > range.Max ||
            !tokens.ContainsKey("input_ids") || tokens.Count != manifest.Inputs.Length)
            throw Invalid();

        foreach (var port in manifest.Inputs)
        {
            long max = port.Name switch
            {
                "attention_mask" => 1,
                "input_ids" when manifest.Capture?.Generation is { } generation => generation.VocabSize - 1L,
                _ => int.MaxValue
            };
            if (port.Name is not ("input_ids" or "attention_mask" or "token_type_ids") || port.Dtype != "int64" || port.Role != "input" ||
                port.Shape is not [{ Symbol: "batch" }, { Symbol: "sequence" }] ||
                !tokens.TryGetValue(port.Name, out var ids) || ids == null || ids.Length != result.Length ||
                ids.Any(id => id < 0 || id > max))
                throw Invalid();
        }
        return (tokens, new(result.ClassName, result.Length, result.Truncated, ProcessorBinding.Decoder(snapshot, manifest)));
    }

    private static InvalidDataException Invalid() =>
        new("The vocabulary, model inputs and text encoding must match.");
}
