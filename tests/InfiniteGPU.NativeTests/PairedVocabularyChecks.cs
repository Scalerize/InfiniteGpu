using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class PairedVocabularyChecks
{
    internal static async Task VerifyAsync(string[] args, CancellationToken ct)
    {
        if (args is ["--split", .. var fixture])
        {
            await SplitAsync(fixture, ct);
            return;
        }
        if (args is not [var path, var source, var inputIds, var outputIds, var translated])
            throw new ArgumentException("Expected a sequence repository, source text, expected source IDs, target IDs and decoded output.");
        set_num_threads(1);
        static long[] Ids(string text) => Array.ConvertAll(text.Split(','), long.Parse);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-PairedPieces-");
        try
        {
            using var hub = new HubClient(new RepositoryFixture(path));
            var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            var decoder = bundle.Decoder ?? throw new InvalidDataException("A text decoder is required.");
            var config = decoder.Config;
            var network = bundle.Network!;
            var mapping = decoder.SentencePiece?.Mapping ?? throw new InvalidDataException("Missing external vocabulary.");
            if (mapping.Rows != config.VocabSize)
                throw new InvalidDataException("Decoder width does not match the output dictionary.");
            int eos = config.EosTokenId!.Value.GetInt32();
            var target = await hub.TokenizerAsync(decoder, ct);
            if (bundle.VocabularyBytes != checked(mapping.EncoderVocabularyBytes + target.Length))
                throw new InvalidDataException("Missing source or target tokenizer memory reservation.");
            if (bundle.VocabularyFor(new(0, 1)) != mapping.EncoderVocabularyBytes ||
                bundle.VocabularyFor(new(1, network.Layers)) != 0 ||
                bundle.VocabularyFor(new(network.Blocks - 1, 1)) != bundle.VocabularyBytes ||
                bundle.VocabularyFor(new(0, network.Blocks)) != bundle.VocabularyBytes)
                throw new InvalidDataException("A tokenizer was charged to the wrong stage.");
            var first = HubClient.StageFiles(bundle, new(0, 1));
            if (!first.Any(x => x.Name == PairedSentencePiece.Source) || first.Any(x => x.Name == "tokenizer.json"))
                throw new InvalidDataException("Unexpected source vocabulary metadata.");
            var middle = HubClient.StageFiles(bundle, new(1, network.Layers));
            if (middle.Any(x => x.Name is "tokenizer.json" or PairedSentencePiece.Source or PairedSentencePiece.Vocabulary))
                throw new InvalidDataException("An intermediate layer downloaded tokenizer data.");
            var file = bundle.Files.Single(f => f.Name == "tokenizer.json");
            var tokenizerPath = Path.Combine(temp.FullName, file.Name);
            await hub.DownloadAsync(bundle.ForCatalog(), file with { Content = null }, tokenizerPath, ct);
            if (!(await File.ReadAllBytesAsync(tokenizerPath, ct)).SequenceEqual(target))
                throw new InvalidDataException("A fresh vocabulary differs between the standalone worker and leader.");

            var limits = new PipelineRuntimeLimits();
            var job = new PipelineJob(bundle.Repository, bundle.Revision, "text2text-generation", 0, [], [], 4, PipelineBundle.Runtime, limits);
            var stage = new StageContext(temp.FullName, path, null!, new(job, new Dictionary<string, JsonElement>()),
                limits, ct);
            using var pieces = PairedTextSource.Open(stage) ?? throw new InvalidDataException("Missing source tokenizer.");
            var encoded = pieces.Ids(source, eos);
            if (!encoded.SequenceEqual(Ids(inputIds)))
                throw new InvalidDataException($"Source IDs: {string.Join(',', encoded)}");
            using var tokenizer = new CheckpointTokenizer(temp.FullName, temp.FullName);
            string decoded = tokenizer.Decode(Ids(outputIds));
            if (decoded != translated) throw new InvalidDataException($"Target text: {decoded}");
            Console.WriteLine($"PASS paired vocabularies, {inputIds} -> {outputIds}, {mapping.EncoderVocabularyBytes} B source, {target.Length} B decoder.");

            foreach (string missing in new[] { PairedSentencePiece.Source, PairedSentencePiece.Target, PairedSentencePiece.Vocabulary })
                await MissingAsync(path, missing, ct);

            var targetModel = await File.ReadAllBytesAsync(Path.Combine(path, PairedSentencePiece.Target), ct);
            var vocab = await File.ReadAllBytesAsync(Path.Combine(path, mapping.Vocabulary), ct);
            Invalid(() => PairedSentencePiece.Decoder(targetModel, vocab, mapping.Rows, eos, mapping.Padding, target.Length - 1, ct));
            Invalid(() => PairedSentencePiece.Decoder(targetModel, vocab, mapping.Rows - 1, eos, mapping.Padding, target.Length, ct));
            Invalid(() => PairedSentencePiece.Decoder(targetModel, """{"<unk>":1,"a":1}"""u8.ToArray(),
                mapping.Rows, eos, null, target.Length, ct));
            Invalid(() => PairedSentencePiece.Decoder(targetModel, """{"<unk>":0,"a":2}"""u8.ToArray(),
                mapping.Rows, eos, null, target.Length, ct));
            CheckPositions();
            CheckPhrases();
            Console.WriteLine("PASS missing paired files, malformed IDs, byte bounds, static positions and bounded phrase suppression.");
        }
        finally { temp.Delete(true); }
    }

    private static void Invalid(Action test)
    {
        try { test(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Invalid target vocabulary was accepted.");
    }

    private static void CheckPositions()
    {
        using var scope = NewDisposeScope();
        foreach (int width in new[] { 2, 5, 16, 63 })
        {
            var input = ones(1, 3, width);
            var output = SinusoidalPositions.Add(input, 3);
            var values = output.data<float>().ToArray();
            int half = (width + 1) / 2;
            for (int i = 0; i < values.Length; ++i)
            {
                int row = i / width, feature = i % width;
                int band = feature % half;
                double phase = (3 + row) * Math.Pow(10000.0, -2.0 * band / width);
                double expected = 1 + (feature < half ? Math.Sin(phase) : Math.Cos(phase));
                if (Math.Abs(values[i] - expected) > 2e-7) throw new InvalidDataException("Incorrect sinusoidal position.");
            }
            if (input.min().item<float>() != 1 || input.max().item<float>() != 1)
                throw new InvalidDataException("Position encoding modified the caller's tensor.");
        }
    }

    private static void CheckPhrases()
    {
        using var scope = NewDisposeScope();
        var single = new GenerationSettings { BadWordsIds = [[3]] };
        var multi = single with { BadWordsIds = [[3], [1, 2, 4]] };
        if (single.RequiredHistory(int.MaxValue) != 0 || multi.RequiredHistory(int.MaxValue) != 2 ||
            multi.RequiredHistory(128, 3) != 128)
            throw new InvalidDataException("A short forbidden phrase must not reserve the entire target history.");
        Invalid(() => (multi with { BadWordsIds = [[]] }).RequiredHistory(10));
        var rules = new DecoderRestrictions(multi, null, int.MaxValue);
        foreach (var (token, expected) in new[] { (1, 4), (2, 2), (2, 4), (1, 4), (2, 2) })
        {
            rules.Observe(token);
            if (rules.Select(tensor(new float[] { 0, 1, 2, 4, 3 }), false) != expected)
                throw new InvalidDataException("A forbidden phrase crossed the token ring incorrectly.");
        }
    }
}
