using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    /// <summary>Inspect the codec header and, optionally, compare the code indices before decoding any signal.</summary>
    internal static async Task CodebookAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var source, var count, var chunk, var capacities, var text, .. var options] ||
            options is not ([] or ["--compare"]))
            throw new ArgumentException("Expected a checkpoint, frame count, chunk size, worker MiB, text and optional --compare.");
        int frames = int.Parse(count);
        var offers = LocalOffers(capacities);
        set_num_threads(1);
        using var hub = new HubClient(new RepositoryFixture(source));
        var catalog = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        var bundle = catalog.ForTask("text-to-audio", frames);
        var revision = bundle.ForCatalog().CodebookDecoder ?? throw new InvalidDataException("Missing feedback revision.");
        var config = revision.Config;
        var shape = config.Shape;
        var head = config.Hybrid!.Feedback!;
        var path = bundle.Network!.Hybrid!;
        var codec = path.Model.Codec!;
        InspectCodec(source, bundle, head, codec);
        var archive = new SafeTensorArchive(source);
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Codebook-");
        try
        {
            string root = temp.FullName;
            File.Copy(Path.Combine(source, "tokenizer.json"), Path.Combine(root, "tokenizer.json"));
            int[] ids;
            using (var tokenizer = new CheckpointTokenizer(root, root))
            {
                int start = HybridInference.SpeechMarker(tokenizer, head.StartToken, head.Markers.AudioStartToken);
                ids = MediaPromptTokens.Encode(tokenizer, MediaLayout.ForHybrid(path, head.Markers), text,
                    config.VocabSize, [], start);
            }
            var work = new Workload(checked(ids.Length + frames - 1), Math.Min(int.Parse(chunk), ids.Length),
                InferenceOnly: true, WeightBytes: config.Dtype == "bfloat16" ? 2 : 4, Frames: frames,
                ReturnToEmbedding: shape.Tied, SourceWeightBytes: config.SourceWeightBytes)
                { StreamWeights = true }.WithTokenizer(revision.VocabularyBytes, 16);
            var plan = PipelinePlanner.Plan(shape, work, offers, offers.Length);
            var split = plan.Stages.Select(p => p.Layers).ToArray();
            Console.WriteLine($"{ids.Length} input tokens, {work.ChunkTokens} per chunk, " +
                $"{8 * work.WeightBytes}-bit compute, {split.Length} simulated worker budgets.");
            Console.WriteLine($"Depth passes {head.Codes.Schedule}, temperature {head.Sampling.Temperature}, " +
                $"penalty {head.Sampling.Penalty}, window {head.Sampling.Window}.");
            bool inspect = options.Length == 0;
            string reference = await ForwardAsync([new(0, config.NumHiddenLayers)]);
            string result = await ForwardAsync(split);
            if (reference != result) throw new InvalidDataException("Codebook indices changed across the layer cut.");
            Console.WriteLine(inspect ? "PASS codec header and disjoint predictor assignment." :
                $"PASS {config.NumHiddenLayers} layers, exact codebook indices, SHA-256 {result}.");

            async Task<string> ForwardAsync(LayerRange[] ranges)
            {
                var stages = new List<IDecoderStage>();
                var used = new HashSet<string>();
                CodebookFeedback? predictor = null;
                try
                {
                    foreach (var range in ranges)
                    {
                        var definition = new StageDefinition(config, work, range);
                        var slices = await LocalWeightsAsync(hub, revision, archive, definition, used, ct);
                        long stored = slices.Values.Sum(t => t.Length);
                        if (PipelinePlanner.StoredBytes(shape, work, range) != stored ||
                            PipelinePlanner.DiskBytes(shape, work, range) != stored +
                                (definition.First ? work.LeaderCodeFileBytes(shape) + revision.VocabularyBytes : 0))
                            throw new InvalidDataException("Incorrect codebook storage reservation.");
                        if (inspect) continue;
                        var stage = new DecoderStage(definition, new Union(slices), definition.PeakBytes, ct: ct);
                        stages.Add(stage);
                        if (definition.First) predictor = new(stage, root);
                    }
                    var expected = WeightLayout.ForStage(shape, new(0, shape.Layers), work.ReturnToEmbedding);
                    if (!used.SetEquals(expected.Select(w => w.Name)))
                        throw new InvalidDataException("Incomplete or unexpected predictor tensors.");
                    if (inspect) return "";
                    if (predictor == null || !predictor.Encode(text).SequenceEqual(ids))
                        throw new InvalidDataException("Inconsistent feedback prompt.");
                    await using var pipeline = new DecoderPipeline(stages);
                    stages.Clear();
                    bool complete = false;
                    var timer = Stopwatch.StartNew();
                    await foreach (var item in pipeline.GenerateBatchAsync([ids], frames, ct))
                    {
                        if (complete || item.Sequence != 0) throw new InvalidDataException("Out-of-order predictions.");
                        complete = item.Final;
                        Console.WriteLine($"  t={timer.Elapsed.TotalSeconds:F3}s step {item.Position}");
                    }
                    if (!complete) throw new InvalidDataException("Incomplete prediction.");
                    timer.Stop();
                    using var process = Process.GetCurrentProcess();
                    Console.WriteLine($"{ranges.Length} stages, {timer.Elapsed.TotalSeconds:F3}s, " +
                        $"process peak {process.PeakWorkingSet64 >> 20} MiB");
                    return VerifyCodes(Path.Combine(root, CodebookReceipt.FileName(0)), frames, codec);
                }
                finally
                {
                    foreach (var stage in stages) await stage.DisposeAsync();
                    predictor?.Dispose();
                }
            }
        }
        finally { temp.Delete(true); }
    }

    private static void InspectCodec(string source, PipelineBundle bundle, HybridFeedbackGeometry head,
        HybridCodecGeometry codec)
    {
        codec.Validate(head.Codes);
        var archive = new SafeTensorArchive(Path.Combine(source, "audio_tokenizer"));
        var network = bundle.Network!;
        var costs = new long[codec.Blocks];
        int included = 0;
        foreach (var tensor in archive.Tensors)
        {
            string name = "audio_tokenizer." + tensor.Name;
            int block = codec.BlockOf(name);
            if (block < 0)
            {
                if (network.Includes(name, new(0, network.Blocks)))
                    throw new InvalidDataException("Selected an unused codec tensor.");
                continue;
            }
            if (network.Includes(name, new(0, 1)) || !network.Includes(name, new(block + 1, 1)))
                throw new InvalidDataException("Incorrect codec tensor boundary.");
            costs[block] += tensor.Length;
            included++;
        }
        if (costs.Any(bytes => bytes == 0) || network.Blocks != codec.Blocks + 1)
            throw new InvalidDataException("Missing codec block.");
        Console.WriteLine($"Codec headers only, {included}/{archive.Tensors.Count} tensors, {costs.Sum()} B, " +
            $"{codec.Blocks} blocks, alphabet {codec.Codebooks} x {codec.CodebookSize}, " +
            $"radices {codec.Levels}, stride {codec.FrameSamples} at {codec.SampleRate} Hz.");
    }

    private static string VerifyCodes(string path, int maximum, HybridCodecGeometry codec)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 4096,
            FileOptions.DeleteOnClose);
        using var reader = new BinaryReader(file);
        if (!reader.ReadBytes(5).AsSpan().SequenceEqual("IGPA\x01"u8) || reader.ReadInt32() != 1 ||
            reader.ReadInt32() != 1 || reader.ReadInt32() != 3 || reader.ReadInt32() != 2)
            throw new InvalidDataException("Invalid intermediate codebook protocol.");
        int rows = reader.ReadInt32(), columns = reader.ReadInt32();
        if (rows < 1 || rows > maximum || columns != codec.Codebooks || file.Length != CodebookReceipt.Size(rows, columns))
            throw new InvalidDataException("Invalid codebook matrix dimensions.");
        for (int i = 0; i < rows; i++)
            for (int j = 0; j < columns; j++)
                if ((uint)reader.ReadInt32() >= codec.CodebookSize)
                    throw new InvalidDataException("Code outside the codec alphabet.");
        file.Position = 0;
        Console.WriteLine($"  {rows} x {columns} valid integer indices, {file.Length} B, no codec execution.");
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
