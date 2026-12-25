using System.Diagnostics;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static SentencePieceFixture;

internal static partial class SentencePieceChecks
{
    private static readonly string[] Samples =
    [
        "Hello world", "Hello, world!", "L’été à Paris, où est la gare ?", "Ce garçon dit : « Bonjour, ça va ? »",
        "é e\u0301", "   spaced  words  ", "\tHi\n\nworld!", "☕️ 🥐 😀 🪽 🔬", "漢字 العربية Ελληνικά 한글",
        "<unk>", "ab<unk>cd", "a </s> b", "a▁b", "a<extra_id_99><extra_id_0>b"
    ];

    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-SentencePiece-");
        try
        {
            await SyntheticAsync(root, ct);
            await HubAsync(root, ct);
            if (args is [var path, var bytes, var reference, .. var native])
            {
                await GgufAsync(root, path, long.Parse(bytes), reference, ct);
                foreach (string model in native) Native(root, model, ct);
            }
            else if (args.Length != 0) throw new ArgumentException("Expected a GGUF header, total bytes, reference tokenizer and optional model directories.");
        }
        finally { root.Delete(true); }
    }

    private static async Task SyntheticAsync(DirectoryInfo root, CancellationToken ct)
    {
        var input = new SentencePieceFixture();
        var header = await ParseAsync(input.Header(), ct);
        int limit = new HubReadPolicy().MaxMetadataBytes;
        byte[] direct = GgufVocabulary.Build(header, limit, ct);
        byte[] native = SentencePieceVocabulary.Build(input.Proto(), null, null, null, limit, ct);
        Require(direct.SequenceEqual(native), "BPE conversion differs across containers.");
        string offline = root.CreateSubdirectory("native").FullName;
        File.WriteAllBytes(Path.Combine(offline, "tokenizer.model"), input.Proto());
        using var processor = new DecoderTokenizer(offline);
        using var encoder = new CheckpointTokenizer(offline, root.FullName);
        Require(processor.Encode("abc").SequenceEqual([1, 3, 4, 8]), "The highest score must win even when it has a larger ID.");
        var ids = processor.Encode("☃");
        Require(ids.SequenceEqual([1, 3, FirstByte + 0xe2, FirstByte + 0x98, FirstByte + 0x83]) &&
            processor.Decode(ids) == "☃", "Incorrect UTF-8 byte handling.");
        Require(processor.Encode("<unk>").SequenceEqual([1, 0]) && processor.Decode([0]) == "", "Unknown handling.");
        Require(encoder.Ids("abc", true).SequenceEqual([1L, 3L, 4L, 8L]), "Encoder and decoder tokenizers disagree.");
        Require(!File.Exists(Path.Combine(offline, "tokenizer.json")), "Offline conversion modified the checkpoint.");

        await Reject(async () => GgufVocabulary.Build(await ParseAsync(input.Header(missing: true), ct), limit, ct));
        await Reject(async () => GgufVocabulary.Build(await ParseAsync(input.Header(scoreType: 5), ct), limit, ct));
        await Reject(async () => GgufVocabulary.Build(await ParseAsync(input.Header(invalid: true), ct), limit, ct));
        await Reject(() => Task.FromResult(GgufVocabulary.Build(header, direct.Length - 1, ct)));
        await Reject(() => Task.FromResult(SentencePieceReader.Read(input.Proto()[..^1], ct)));
        await Reject(() => Task.FromResult(SentencePieceReader.Read(input.Proto(3), ct)));
        await Reject(() => Task.FromResult(SentencePieceReader.Read([10, 0xff, 0xff, 0xff, 0xff, 15], ct)));
        await Reject(() => Task.FromResult(SentencePieceVocabulary.Build(input.Proto(), null, null,
            "{\"<bad>\":5000}"u8.ToArray(), limit, ct)));
        Console.WriteLine("PASS GGUF/ModelProto equality, score order, UTF-8 fallback, <unk>, malformed headers and limits.");
    }

    private static async Task GgufAsync(DirectoryInfo root, string path, long bytes, string reference, CancellationToken ct)
    {
        var policy = new HubReadPolicy();
        await using var input = File.OpenRead(path);
        long traffic = 0;
        var header = await GgufHeader.ReadAsync(bytes, policy.MaxHeaderBytes, true, async (offset, memory, cancel) =>
        {
            input.Position = offset;
            await input.ReadExactlyAsync(memory, cancel);
            traffic += memory.Length;
        }, ct);
        Require(traffic <= header.DataOffset && input.Position <= header.DataOffset, "Read exceeded GGUF metadata.");
        var watch = Stopwatch.StartNew();
        var content = GgufVocabulary.Build(header, policy.MaxMetadataBytes, ct);
        watch.Stop();
        Compare(root, "GGUF", content, reference);
        Console.WriteLine($"PASS {header.Vocabulary} GGUF pieces, {traffic} header bytes, conversion {watch.Elapsed.TotalMilliseconds:F1} ms.");
    }

    private static void Native(DirectoryInfo root, string model, CancellationToken ct)
    {
        var content = SentencePieceVocabulary.FromDirectory(model, ct: ct) ?? throw new InvalidDataException("Missing native model.");
        Compare(root, new DirectoryInfo(model).Name, content, model);
    }

    private static void Compare(DirectoryInfo root, string format, byte[] content, string reference)
    {
        var converted = root.CreateSubdirectory("reference");
        File.WriteAllBytes(Path.Combine(converted.FullName, "tokenizer.json"), content);
        if (!File.Exists(Path.Combine(reference, "tokenizer.json"))) throw new InvalidDataException("A reference tokenizer.json is required.");
        using var expected = new DecoderTokenizer(reference);
        using var actual = new DecoderTokenizer(converted.FullName);
        foreach (string text in Samples)
        {
            var ids = expected.Encode(text);
            var result = actual.Encode(text);
            Require(ids.SequenceEqual(result) && actual.Decode(result) == expected.Decode(ids), "Token ID or decode mismatch for " + text);
        }
        Console.WriteLine($"PASS {format} {Samples.Length} reference strings, identical IDs and decodes, {content.Length} converted bytes.");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return; }
        throw new InvalidOperationException("Accepted invalid tokenizer data.");
    }

    private static void Require(bool expected, string message)
    {
        if (!expected) throw new InvalidDataException(message);
    }
}
