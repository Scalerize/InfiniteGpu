using System.Text.Json;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;

internal static class TokenizerWindowChecks
{
    internal static void Verify()
    {
        var root = Directory.CreateTempSubdirectory("infinitegpu-token-windows-");
        try
        {
            string path = Path.Combine(root.FullName, "tokenizer.json");
            var vocabulary = Enumerable.Range(0, 2048).ToDictionary(i => i == 0 ? "[UNK]" : $"v{i}", i => i);
            var expected = Enumerable.Range(1, 1500).ToArray();
            string prompt = string.Join(' ', expected.Select(i => $"v{i}"));
            foreach (bool late in new[] { false, true })
            foreach (bool pad in new[] { false, true })
            foreach (bool truncate in new[] { false, true })
            {
                var policy = new
                {
                    padding = pad ? new { direction = "Right", strategy = new { Fixed = 16 }, pad_id = 0, pad_type_id = 0, pad_token = "[UNK]" } : null,
                    truncation = truncate ? new { direction = "Right", strategy = "LongestFirst", max_length = 512, stride = 0 } : null
                };
                var source = new
                {
                    version = "1.0", pre_tokenizer = new { type = "Whitespace" },
                    model = new { type = "WordLevel", unk_token = "[UNK]", vocab = vocabulary }
                };
                var bytes = late
                    ? JsonSerializer.SerializeToUtf8Bytes(new { source.version, source.pre_tokenizer, source.model, policy.padding, policy.truncation })
                    : JsonSerializer.SerializeToUtf8Bytes(new { source.version, policy.truncation, policy.padding, source.pre_tokenizer, source.model });
                File.WriteAllBytes(path, bytes);
                using var decoder = new DecoderTokenizer(root.FullName, root.FullName);
                using var multi = new CheckpointTokenizer(root.FullName, root.FullName);
                if (!decoder.Encode("v3").SequenceEqual([3]) || !decoder.Encode(prompt).SequenceEqual(expected) ||
                    !multi.Ids("v3").SequenceEqual([3L]) || !multi.Ids(prompt).SequenceEqual(expected.Select(i => (long)i)) ||
                    root.EnumerateFiles().Count() != 1 || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("A static tokenizer setting changed the original prompt or input file.");
            }
            Console.WriteLine("PASS 8 early/late truncation and padding configurations, 1 and 1500 tokens per tokenizer.");
        }
        finally { root.Delete(true); }
    }
}
