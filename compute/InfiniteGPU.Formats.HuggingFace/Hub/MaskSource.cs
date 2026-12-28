using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Restrict only the mask operation. A missing marker does not invalidate
    // the encoder's features, supervised heads or tensor-based graph capture.
    private async Task<TensorProgram> BindMaskAsync(PipelineBundle bundle, TensorProgram program, JsonElement config,
        List<PipelineFile> files, HubReadPolicy policy, CancellationToken ct)
    {
        const string task = "fill-mask";
        byte[]? settings = await ReadRoleAsync("tokenizer_config.json");
        byte[]? specials = await ReadRoleAsync("special_tokens_map.json");
        var marker = EncoderMask.Resolve(program.Implementation, TokenMetadata.Property(config, "mask_token"),
            TokenMetadata.Property(config, "mask_token_id"), settings, specials);
        if (marker == null || marker.Id >= program.MaskRows || !await HasMarkerAsync(marker))
        {
            var remaining = program.Tasks.Where(t => t != task).ToArray();
            if (remaining.Length == 0) throw new NotSupportedException(TensorProgram.MissingMask);
            return program with
            {
                Tasks = remaining, ComponentTasks = program.ComponentTasks.Where(t => t.Name != task).ToArray()
            };
        }
        if (marker.Text == EncoderMask.Default(program.Implementation)) return program;
        return program with
        {
            ComponentTasks = [.. program.ComponentTasks.Where(t => t.Name != task), new(task)]
        };

        async Task<byte[]?> ReadRoleAsync(string name)
        {
            int index = files.FindIndex(f => f.Name == name);
            if (index < 0) return null;
            var file = files[index];
            var bytes = await ReadDescriptionAsync(Address(bundle, file), file, policy, ct);
            files[index] = file with { Content = bytes, Digest = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
            return bytes;
        }

        async Task<bool> HasMarkerAsync(EncoderMask symbol)
        {
            // The catalog checks the pinned vocabulary. A worker reads that
            // vocabulary only in stages that actually tokenize the input.
            if (policy.CheckpointHeaders != null) return true;
            var vocabulary = files.FirstOrDefault(f => f.Name == "tokenizer.json");
            string split = files.Any(f => f.Name == "merges.txt") ? "vocab.json" : "vocab.txt";
            vocabulary ??= files.FirstOrDefault(f => f.Name == split);
            if (vocabulary == null) return false;
            var bytes = await ReadDescriptionAsync(Address(bundle, vocabulary), vocabulary, policy, ct);
            return new MaskVocabulary(symbol.Text, symbol.Id, program.MaskRows, ct).Contains(vocabulary.Name, bytes);
        }
    }
}
