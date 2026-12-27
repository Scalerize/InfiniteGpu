using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class EncoderOperationChecks
{
    private const string Operation = "zero-shot-classification";
    private enum Head { InverseLabels, SingleSegment, PairProjection, TiedMask, CustomMask, CustomJsonMask }

    internal static async Task RunAsync(CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-EncoderOperations-");
        try
        {
            CheckActivationAliases();
            await SpeechWithoutVocabularyAsync(temp.CreateSubdirectory("acoustic").FullName, ct);
            foreach (var head in Enum.GetValues<Head>())
                await PredictionAsync(temp.CreateSubdirectory(head.ToString()), head, ct);
            await MaskMetadataAsync(temp.CreateSubdirectory("invalid-mask").FullName, ct);
        }
        finally { temp.Delete(true); }
    }

    private static async Task PredictionAsync(DirectoryInfo temp, Head head, CancellationToken ct)
    {
        string Folder(string name) => temp.CreateSubdirectory(name).FullName;
        string source = Folder("source");
        new Fixture().Write(source, head);
        string operation = head switch
        {
            Head.PairProjection => "sentence-similarity",
            Head.TiedMask or Head.CustomMask or Head.CustomJsonMask => "fill-mask",
            _ => Operation
        };
        if (head == Head.InverseLabels)
        {
            await TaggedProjectionAsync(source, ct);
            await WithoutTokenizerAsync(source, ct);
        }
        using var hub = new HubClient(new RepositoryFixture(source));
        var read = new HubReadPolicy();
        var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct, read);
        if (!bundle.Supports(operation) || bundle.Supports("token-classification") ||
            bundle.ForOperation(operation).RequiredRuntime != PipelineBundle.ComponentRuntime ||
            bundle.ForOperation("text-classification").RequiredRuntime != PipelineBundle.Runtime ||
            Masked(head) && bundle.Network?.TiedOutputEmbedding != true)
            throw new InvalidDataException("A projection selected the wrong operation or version.");
        var limits = new PipelineRuntimeLimits();
        var worker = await hub.InspectAsync(bundle.Repository, bundle.Revision, ct,
            ComponentSelection.Replay(read, null, null, bundle.CheckpointHeaders()));
        int blocks = bundle.Network!.Blocks;
        var model = worker.ForAssignment(operation, 1, blocks, PipelineBundle.ComponentRuntime);
        if (Custom(head)) await InvalidMaskDigestAsync(hub, worker, Path.Combine(temp.FullName, "fault.json"), ct);
        var prior = worker.ForAssignment(operation, 1, blocks, PipelineBundle.Runtime);
        if (!model.SupportsAssignment(operation, PipelineBundle.ComponentRuntime) ||
            prior.SupportsAssignment(operation, PipelineBundle.Runtime) != (head is Head.InverseLabels or Head.TiedMask))
            throw new InvalidDataException("A legacy worker was offered a shape it could not read.");
        var job = new PipelineJob(model.Repository, model.Revision, operation, model.Bytes,
            [], [], 1, model.RequiredRuntime, limits);
        var inputs = new Dictionary<string, JsonElement>
        {
            ["text"] = JsonSerializer.SerializeToElement(Custom(head) ? Marker : head == Head.TiedMask ? "[MASK]" : "red")
        };
        if (head == Head.PairProjection) inputs["other"] = JsonSerializer.SerializeToElement("sport");
        if (operation == Operation) inputs["labels"] = JsonSerializer.SerializeToElement(new[] { "sport" });
        string full = Folder("full");
        await hub.MaterializeAsync(model, new(0, blocks), read, full, ct);
        var current = PipelineRunner.RunModel(Folder("subject"), full, new(job, inputs), limits, 1, ct);
        CheckScore(current, head);
        if (head is Head.InverseLabels or Head.TiedMask)
        {
            var previous = PipelineRunner.RunModel(Folder("legacy"), full,
                new(job with { Runtime = PipelineBundle.Runtime }, inputs), limits, 1, ct);
            CheckScore(previous, head, legacy: true);
        }
        var stages = Enumerable.Range(0, blocks).Select(i => new PipelineStage(i, 1, 1 << 20, 1 << 20)).ToArray();
        var chain = new OfflineStageChain(job, inputs, stages, 1, 1, false, Folder, _ => { });
        for (int i = 0; i < blocks; ++i)
        {
            string stage = Folder($"weights-{i}");
            await hub.MaterializeAsync(model, new(i, 1), read, stage, ct);
            var result = chain.Run(i, stage, false, ct);
            if (i == blocks - 1) CheckScore(result, head);
        }
        string message = head switch
        {
            Head.InverseLabels => "inverse-only NLI and historical V1 label order",
            Head.SingleSegment => "one segment table without implicit segment ID 1",
            Head.PairProjection => "pair scorer through a 5-channel projection",
            Head.TiedMask => "masked token, tied output and decoder bias alias with V1 replay",
            Head.CustomMask => "custom mask in a split tokenizer",
            Head.CustomJsonMask => "custom mask in a JSON tokenizer",
            _ => throw new InvalidDataException()
        };
        Console.WriteLine($"PASS {message}, serial and {blocks} stages.");
    }

    private static async Task TaggedProjectionAsync(string source, CancellationToken ct)
    {
        const string repo = RepositoryFixture.Repository, revision = RepositoryFixture.Revision;
        const string tokens = "token-classification", sequence = "text-classification";
        string file = Path.Combine(source, "config.json");
        byte[] declared = await File.ReadAllBytesAsync(file, ct);
        foreach (string? tag in new string?[] { null, "ner", "sentiment-analysis" })
        {
            await File.WriteAllTextAsync(file, """{"model_type":"unseen","num_attention_heads":2}""", ct);
            var snapshot = new RepositoryFixture.Snapshot(repo, revision, source) { Tag = tag };
            using var hub = new HubClient(new RepositoryFixture(snapshot));
            var model = await hub.InspectAsync(repo, revision, ct);
            string primary = tag switch { "ner" => tokens, "sentiment-analysis" => sequence, _ => "feature-extraction" };
            if (model.Supports(Operation) || model.Supports(sequence) != (tag != "ner") ||
                model.Supports(tokens) != (tag != "sentiment-analysis") ||
                model.Program?.Tasks[0] != primary || tag == null && model.Tag != primary)
                throw new InvalidDataException("A tag chose an incompatible classifier.");
        }
        await File.WriteAllBytesAsync(file, declared, ct);
        using var tagged = new HubClient(new RepositoryFixture(new RepositoryFixture.Snapshot(repo, revision, source)
        { Tag = "ner" }));
        var result = await tagged.InspectAsync(repo, revision, ct);
        if (result.Supports(tokens) || !result.Supports(sequence))
            throw new InvalidDataException("A model card overrode the architecture of the checkpoint.");
        Console.WriteLine("PASS identical label head, ambiguous task, tag aliases and declared architecture.");
    }

    private static void CheckScore(PipelineReply response, Head head, bool legacy = false)
    {
        var result = response.Json ?? throw new InvalidDataException("No prediction.");
        double score, expected;
        if (Masked(head))
        {
            // With zero embedding weights, only the decoder bias distinguishes token 5 ("red").
            if (!legacy && (result[0].GetProperty("token").GetInt64() != 5 ||
                result[0].GetProperty("token_str").GetString() != "red"))
                throw new InvalidDataException("The selected word did not use the masked-token bias.");
            score = result[0].GetProperty("score").GetDouble();
            expected = 1 / (1 + 10 * Math.Exp(legacy ? 0 : -4));
        }
        else if (head == Head.PairProjection)
        {
            score = result.GetProperty("score").GetDouble();
            expected = 1 / (1 + Math.Exp(-2));
        }
        else
        {
            // The score uses entailment (index 0, logit 2) against contradiction (index 1,
            // logit -1). Old leases had no inverse map and used index 2 (-4) against 0.
            if (result.GetProperty("labels")[0].GetString() != "sport")
                throw new InvalidDataException("Unexpected hypothesis.");
            score = result.GetProperty("scores")[0].GetDouble();
            expected = 1 / (1 + Math.Exp(legacy ? 6 : -3));
        }
        if (!(Math.Abs(score - expected) < 1e-6))
            throw new InvalidDataException($"Incorrect {head} score {score}, expected {expected}.");
    }

    private static async Task WithoutTokenizerAsync(string source, CancellationToken ct)
    {
        const string repository = RepositoryFixture.Repository;
        const string revision = RepositoryFixture.Revision;
        var incomplete = new RepositoryFixture.Snapshot(repository, revision, source, name => name != "vocab.txt");
        using var hub = new HubClient(new RepositoryFixture(incomplete));
        try
        {
            await hub.InspectAsync(repository, revision, ct, new() { IncludeAlternatives = true });
            throw new InvalidDataException("A model without a vocabulary accepted text.");
        }
        catch (ModelLoadException error) when (error.Alternatives is { CanCapture: true, CanTokenize: false } &&
            error.InnerException?.Message == TensorProgram.MissingTokenizer)
        {
            Console.WriteLine("PASS missing vocabulary rejects text but preserves numeric capture.");
        }
    }

    private sealed class Fixture : SyntheticCheckpoint
    {
        public void Write(string directory, Head head)
        {
            const string layer = "encoder.layer.0.";
            string[] words = ["[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]", "red", "this", "example", "is", "sport", "."];
            ConfigureMask(directory, head, words);
            Add("embeddings.word_embeddings.weight", words.Length, 8);
            Add("embeddings.position_embeddings.weight", 32, 8);
            if (head == Head.SingleSegment) Add("embeddings.token_type_embeddings.weight", 1, 8);
            Norm("embeddings.LayerNorm", 8);
            foreach (var projection in new[] { "query", "key", "value" }) Linear(layer + "attention.self." + projection, 8, 8);
            Linear(layer + "attention.output.dense", 8, 8);
            Norm(layer + "attention.output.LayerNorm", 8);
            Linear(layer + "intermediate.dense", 16, 8);
            Linear(layer + "output.dense", 8, 16);
            Norm(layer + "output.LayerNorm", 8);
            string key;
            float[] values;
            if (Masked(head))
            {
                Linear("cls.predictions.transform.dense", 8, 8);
                Norm("cls.predictions.transform.LayerNorm", 8);
                key = Custom(head) ? "cls.predictions.bias" : "cls.predictions.decoder.bias";
                Add(key, words.Length);
                values = new float[words.Length];
                values[5] = 4;
            }
            else if (head == Head.PairProjection)
            {
                Linear("classifier.dense", 5, 8);
                Linear("classifier.out_proj", 1, 5);
                key = "classifier.out_proj.bias";
                values = [2];
            }
            else
            {
                Linear("classifier", 3, 8);
                key = "classifier.bias";
                values = [2, -1, -4];
            }
            Save(directory, JsonSerializer.Serialize(new
            {
                model_type = "bert", num_attention_heads = 2,
                architectures = new[] { Masked(head) ? "AcmeForMaskedLM" : "AcmeForSequenceClassification" },
                pair_score = head == Head.PairProjection,
                id2label = head == Head.SingleSegment ? new Dictionary<int, string>
                {
                    [0] = "entailment", [1] = "contradiction", [2] = "neutral"
                } : null,
                label2id = head is Head.InverseLabels or Head.SingleSegment ?
                    new { entailment = 0, contradiction = 1, neutral = 2 } : null
            }), 0);
            var bias = new SafeTensorArchive(directory).Resolve(key);
            using var output = File.OpenWrite(Path.Combine(directory, bias.File));
            output.Position = bias.Offset;
            output.Write(MemoryMarshal.AsBytes<float>(values.AsSpan()));
        }
    }
}
