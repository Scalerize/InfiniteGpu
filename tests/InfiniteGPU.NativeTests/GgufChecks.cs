using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;

internal static class GgufChecks
{
    private static void CompareVocabulary(byte[] vocabulary, string reference)
    {
        var local = Directory.CreateTempSubdirectory("igpu-gguf-");
        try
        {
            File.WriteAllBytes(Path.Combine(local.FullName, "tokenizer.json"), vocabulary);
            using var expected = new DecoderTokenizer(reference);
            using var actual = new DecoderTokenizer(local.FullName);
            string[] phrases =
            [
                "Hello", "The capital of France is", "I'M happy, aren't you? We'll see...",
                "HTTPServer2 XMLData OpenAI C# SIMD", "ÉTÉ à Noël, l’étoile d’Où et e\u0301",
                "中文，こんにちは 세계", "Привіт світ", "مُرَحَّبًا بالعالم", "नमस्ते दुनिया",
                "🚀 🛰️👩🏿‍💻", "42 + 12345678901234.56 = ?", "3/4\r\n\tpath/to/foo///",
                "def a(x):\n    return 'OK!'\n\n", "   spaces\t\t  ", "ßŒİΔπ αβγ\u0301",
                "https://example.org/a_b?foo=1#c", "a\0b", "×÷∈√𝜋⚠︎"
            ];
            int tests = 0;
            foreach (string prompt in phrases)
            foreach (string prefix in new[] { "", " ", "aB", "\n\r\t", "№7" })
            {
                var wanted = expected.Encode(prefix + prompt);
                var got = actual.Encode(prefix + prompt);
                if (!got.SequenceEqual(wanted) || actual.Decode(got) != expected.Decode(wanted))
                    throw new InvalidDataException($"Vocabulary case {tests}: {string.Join(',', got)} vs {string.Join(',', wanted)}.");
                tests++;
            }
            Console.WriteLine($"Tokenizer {tests} multilingual cases identical.");
        }
        finally { local.Delete(true); }
    }

    internal static async Task PrintAsync(string path, long? originalSize, string? reference, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, true);
        int reads = 0;
        long bytes = 0, last = 0;
        var header = await GgufHeader.ReadAsync(originalSize ?? stream.Length, 32 << 20, true, async (offset, memory, cancel) =>
        {
            stream.Position = offset;
            await stream.ReadExactlyAsync(memory, cancel);
            reads++;
            last = stream.Position;
            bytes += memory.Length;
        }, ct);
        if (last > header.DataOffset) throw new InvalidDataException("A probe requested tensor payload.");
        Console.WriteLine($"{header.Architecture}, {header.Vocabulary} tokens, {header.Tensors.Count} tensors, {bytes} metadata bytes over {reads} reads, start {header.DataOffset}.");
        var archive = new GgufArchive(path, header);
        var bytesOfVocabulary = GgufVocabulary.Build(header, 64 << 20, ct);
        Console.WriteLine($"Tokenizer {bytesOfVocabulary.Length} bytes");
        if (reference != null) CompareVocabulary(bytesOfVocabulary, reference);
        var shape = archive.Config.Shape;
        var job = new Workload(128, 16, ReturnToEmbedding: shape.Tied);
        var full = new LayerRange(0, shape.Layers);
        if (archive.Tensors.Sum(t => t.Length) != PipelinePlanner.StoredBytes(shape, job, full))
            throw new InvalidDataException("Incorrect GGUF storage estimate.");
        var plan = PipelinePlanner.Fit(shape, job,
            [new("A", 1080L << 20, 1e9, 1e8, .01), new("B", 1062L << 20, 1e9, 1e8, .01)], 2, new(), false, ct);
        if (plan.Placement?.Stages is not { Count: 2 } stages) throw new InvalidDataException("Failed GGUF test plan.");
        long total = 0;
        foreach (var stage in stages)
        {
            long length = WeightLayout.ForStage(shape, stage.Layers, shape.Tied).Sum(t => archive.Resolve(t.Name).Length);
            if (length != PipelinePlanner.StoredBytes(shape, job, stage.Layers)) throw new InvalidDataException("Wrong download size.");
            total += length;
            Console.WriteLine($"{stage.Worker} {stage.Layers} disk={length} RAM={stage.PeakBytes} streaming={plan.Workload.StreamWeights}");
        }
        long shared = archive.Tensors.Where(t => RotaryWeights.Includes(t.Name)).Sum(t => t.Length);
        if (total != archive.Tensors.Sum(t => t.Length) + (stages.Count - 1) * shared)
            throw new InvalidDataException("Duplicate/missing downloads.");
        foreach (var (key, value) in header.Fields)
        {
            if (value is Array a) Console.WriteLine($"{key} {a.Length} items");
            else if (key.StartsWith(header.Architecture + ".") || key.StartsWith("tokenizer.ggml."))
                Console.WriteLine($"{key} {value}");
        }
        foreach (var group in header.Tensors.GroupBy(t => t.Type))
            Console.WriteLine($"Storage {group.Key} {group.Count()} tensors {group.Sum(t => t.Length)} bytes");
        foreach (var t in header.Tensors.Where(t => !t.Name.StartsWith("blk.") || t.Name.StartsWith("blk.0.") ||
            t.Name.StartsWith("blk.3.")))
            Console.WriteLine($"{t.Name} {t.Type} [{string.Join(',', t.Dimensions)}]");
    }
}
