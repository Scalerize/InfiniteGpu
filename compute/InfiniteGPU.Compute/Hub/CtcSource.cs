using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Keep only the selected CTC dictionary in the sandbox. Never require a decoder for a feature-only job.
    private async Task<bool> SelectCtcSourceAsync(PipelineBundle bundle, List<PipelineFile> files, JsonElement config,
        int size, HubReadPolicy policy, CancellationToken ct)
    {
        int pad = 0;
        if (config.TryGetProperty("pad_token_id", out var value) &&
            (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out pad))) return false;
        if (!files.Any(f => f.Name is "vocab.json" or "tokenizer.json")) return false;
        var settings = await Read("tokenizer_config.json");
        var added = await Read("added_tokens.json");
        foreach (string name in new[] { "vocab.json", "tokenizer.json" })
        {
            var bytes = await Read(name);
            if (bytes == null) continue;
            try
            {
                CtcVocabulary.Read(size, pad, name == "vocab.json" ? bytes : null,
                    name == "tokenizer.json" ? bytes : null, settings, added, ct);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                continue;
            }
            files.RemoveAll(f => f.Name != name && f.Name is "vocab.json" or "tokenizer.json" or "merges.txt");
            return true;
        }
        return false;

        async Task<byte[]?> Read(string name)
        {
            if (files.FirstOrDefault(file => file.Name == name) is not { } entry) return null;
            return entry.Content ?? await ReadFileAsync(Address(bundle, entry), policy.MaxMetadataBytes, ct);
        }
    }
}
