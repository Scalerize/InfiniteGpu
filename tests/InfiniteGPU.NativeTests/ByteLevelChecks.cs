using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;

/// <summary>Exercise an offline compatibility vocabulary using the model producer's documented IDs.</summary>
internal static partial class ByteLevelChecks
{
    internal static async Task VerifyAsync(string folder, string? alternate)
    {
        string json = Path.Combine(folder, "tokenizer-compat", "tokenizer.json");
        var expected = await File.ReadAllBytesAsync(json);
        if (!expected.AsSpan().SequenceEqual(LocalVocabulary.Build(folder)))
            throw new InvalidDataException("Local tokenizer selection changed the compatibility file.");
        await VerifySelectionAsync(folder, expected);
        string[] texts =
        [
            "<|im_start|>system\nReasoning effort is set to high.<|im_end|>\n<|im_start|>user\n",
            "Write a Python function to merge two sorted linked lists.",
            "<|im_end|>\n<|im_start|>assistant\n<think>",
            "Comment ça va, déjà ? 12,25 €\r\n测试 🌍", "a\u0301, c'est l'été. 12345", "مرحبا! สุขสันต์ 週末",
            "<|vision_start|><|image_pad|><|vision_end|><|audio_pad|>"
        ];
        int[][] ids;
        using (var tokenizer = new DecoderTokenizer(folder))
        {
            ids = texts.Select(tokenizer.Encode).ToArray();
            Assert(ids[0], [248045, 8678, 198, 24342, 286, 4879, 369, 716, 310, 1496, 13, 248046, 198, 248045, 846, 198]);
            Assert(ids[1], [7734, 264, 12654, 709, 310, 10562, 1330, 10300, 10278, 11140, 13]);
            Assert(ids[2], [248046, 198, 248045, 74455, 198, 248068]);
            for (int i = 3; i < texts.Length - 1; i++)
                if (tokenizer.Decode(ids[i]) != texts[i]) throw new InvalidDataException("Multilingual round trip failed.");
        }
        using (var checkpoint = new CheckpointTokenizer(Path.GetDirectoryName(json)!, Path.GetTempPath()))
            for (int i = 0; i < texts.Length; i++)
                Assert(checkpoint.Ids(texts[i]).Select(id => (int)id).ToArray(), ids[i]);
        Console.WriteLine($"PASS {expected.Length} B tokenizer, producer IDs, decoder and checkpoint, {texts.Length} inputs.");
        if (alternate != null)
        {
            // Some variants ship the same base vocabulary with a published NFC
            // normalizer. Preserve its behavior instead of forcing either policy.
            using var root = new DecoderTokenizer(alternate);
            Assert(root.Encode(texts[1]), ids[1]);
            int[] accented = root.Encode(texts[4]);
            if (root.Decode(accented) != texts[4].Normalize() || accented.SequenceEqual(ids[4]))
                throw new InvalidDataException("A root vocabulary lost its declared normalization.");
            Console.WriteLine("PASS root variant, equivalent plain text and distinct published normalization.");
        }
    }

    private static void Assert(int[] actual, int[] expected)
    {
        if (!actual.SequenceEqual(expected))
            throw new InvalidDataException($"Vocabulary ID mismatch, got {string.Join(',', actual)}.");
    }
}
