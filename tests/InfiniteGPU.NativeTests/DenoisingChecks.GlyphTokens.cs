using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Text;

internal static partial class DenoisingChecks
{
    private sealed record PromptExample(string Text, long[] Tokens, long[] Glyph);

    private static async Task GlyphTokensAsync(string directory, CancellationToken ct)
    {
        await using var file = File.OpenRead(Path.Combine(directory, "reference.json"));
        var examples = await JsonSerializer.DeserializeAsync<PromptExample[]>(file, JsonSerializerOptions.Web, ct);
        if (examples is not { Length: > 0 }) throw new InvalidDataException("A tokenizer reference is required.");
        using var tokenizer = new CheckpointTokenizer(directory, directory);
        var glyph = new ByteTokenizer(directory, 1510);
        int compared = 0, index = 0;
        foreach (var example in examples)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            var full = GlyphVideoPrompts.Conversation(tokenizer, example.Text, DualStreamVideo.GlyphPrompt);
            Compare("conversation", full, example.Tokens);
            var clipped = GlyphVideoPrompts.Conversation(tokenizer, example.Text, 4);
            Compare("truncation", clipped, example.Tokens.Take(DualStreamVideo.GlyphPrefix + 4).ToArray());
            Compare("glyph", GlyphVideoPrompts.Characters(example.Text, glyph), example.Glyph);
        }
        Console.WriteLine($"PASS {examples.Length} conversations, glyph prompts and truncations, {compared} token IDs.");

        void Compare(string role, long[] actual, long[] expected)
        {
            int i = 0;
            while (i < actual.Length && i < expected.Length && actual[i] == expected[i]) i++;
            if (actual.Length != expected.Length || i != expected.Length)
                throw new InvalidDataException($"Example {index}, {role}, mismatch at {i}, {actual.Length} vs {expected.Length} IDs.");
            compared += i;
        }
    }
}
