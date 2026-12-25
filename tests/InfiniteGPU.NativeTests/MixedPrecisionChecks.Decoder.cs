using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    private static readonly JsonSerializerOptions ModelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static void CheckTokenizer(string model, string prompt)
    {
        var staging = Directory.CreateTempSubdirectory("InfiniteGPU-Tokenizer-");
        try
        {
            long start = Stopwatch.GetTimestamp();
            int[] ids;
            using (var language = new DecoderTokenizer(model))
            {
                ids = language.Encode(prompt);
                if (ids.Length == 0 || language.Decode(ids).Trim() != prompt.Trim())
                    throw new InvalidDataException("Failed native tokenizer round-trip.");
            }
            using var pipelines = new CheckpointTokenizer(model, staging.FullName);
            if (!pipelines.Ids(prompt, true).SequenceEqual(ids.Select(x => (long)x)))
                throw new InvalidDataException("Tokenizer IDs differ between the two native runtimes.");
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"Tokenizer: {ids.Length} matching IDs, both loads and roundtrip " +
                $"{Stopwatch.GetElapsedTime(start).TotalSeconds:F2}s, peak {process.PeakWorkingSet64 / (double)MiB:F1} MiB.");
        }
        finally { staging.Delete(true); }
    }

    private static void CheckTokenizerBudget(string directory, int memory)
    {
        var model = DecoderConfig.Read(directory);
        var shape = model.Shape;
        var vocabulary = new FileInfo(Path.Combine(directory, "tokenizer.json")).Length;
        var first = new LayerRange(0, 1);
        var other = new LayerRange(1, 1);
        foreach (var (workers, width, rank) in new[] { (1, 4, 0), (3, 4, 0), (2, 2, 0), (3, 4, 4) })
        {
            var baseline = new Workload(128, 128, AdapterRank: rank, WeightBytes: width, Frames: 3,
                SourceWeightBytes: model.SourceWeightBytes, ReturnToEmbedding: shape.Tied,
                MatrixWorkspaceBytes: rank == 0 && width == 4 ? MatrixShape.DecoderBytes(shape, 128, 128 * MiB) : 0);
            var job = baseline.WithTokenizer(vocabulary, 16);
            if (Ram(job, first) - Ram(baseline, first) != 16 * vocabulary ||
                Disk(job, first) - Disk(baseline, first) != vocabulary || Disk(job, other) != Disk(baseline, other) ||
                Ram(job, other) != Ram(baseline, other)) throw new InvalidDataException("Vocabulary reservation is not leader-only.");
            var offers = Enumerable.Range(1, workers).Select(i => new WorkerOffer($"PC{i}", memory * MiB,
                12e9, 15e6, .020, Cached: false, CacheLimitBytes: 2L << 30)).ToArray();
            var before = Place(baseline);
            var after = Place(job);
            var initial = before.Placement!;
            var adjusted = after.Placement!;
            long total = adjusted.Stages.Sum(s => Disk(job, s.Layers)) - vocabulary;
            if (total != initial.Stages.Sum(s => Disk(baseline, s.Layers)))
                throw new InvalidDataException("The tokenizer changed the model payload size.");
            Console.WriteLine($"{workers}x{memory}MiB, {before.Workload.WeightBytes * 8} -> " +
                $"{after.Workload.WeightBytes * 8}-bit rank {rank}: {Show(initial)} -> {Show(adjusted)}, " +
                $"{total} model bytes, {vocabulary} tokenizer bytes on the leader.");

            long Ram(Workload w, LayerRange r) => PipelinePlanner.EstimateBytes(shape, w, r);
            long Disk(Workload w, LayerRange r) => PipelinePlanner.DiskBytes(shape, w, r);
            PlacementAttempt Place(Workload w)
            {
                var plan = PipelinePlanner.Fit(shape, w, offers, workers, new(), rank > 0, default);
                if (plan.Placement == null) throw new InvalidDataException("No placement.");
                return plan;
            }
            static string Show(PipelinePlacement p) => string.Join("/", p.Stages.Select(s =>
                $"{s.Layers.Count}L {s.PeakBytes / (double)MiB:F1}MiB"));
        }
    }

    private static async Task DecoderAsync()
    {
        set_num_threads(1);
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-NVFP4-");
        try
        {
            WriteModel(root);
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            var decoder = DecoderConfig.Read(root.FullName);
            if (revision.Config.Shape != decoder.Shape || decoder.Gated == null)
                throw new InvalidDataException("Hub and offline gated decoder binding differ.");
            var full = new SafeTensorArchive(root.FullName);
            var first = await Run([new(0, 4)], 5);
            var split = await Run([new(0, 2), new(2, 2)], 3);
            var one = await Run([new(0, 1), new(1, 1), new(2, 1), new(3, 1)], 1);
            Compare(first, split);
            Compare(first, one);
            await DenseTests.CheckAsync(root.FullName, "v1 v21 v12 v3 v26", 2, 3, 1);
            Console.WriteLine($"Packed decoder, 4 layers, 1/2/4 stages and 5/3/1-token chunks agree: " +
                $"{string.Join(", ", first.Select(t => $"{t.Id} ({t.Score:F5})"))}.");

            async Task<PredictedToken[]> Run(LayerRange[] ranges, int chunk)
            {
                var job = new Workload(7, chunk, InferenceOnly: true);
                var stages = new List<IDecoderStage>();
                var names = new HashSet<string>();
                foreach (var range in ranges)
                {
                    var path = root.CreateSubdirectory($"{chunk}_{range.Start}").FullName;
                    var stage = new StageDefinition(decoder, job, range);
                    var manifest = await hub.ReadManifestAsync(revision, stage, default);
                    await SafeTensorArchive.StageAsync(full, stage, path, default);
                    var assigned = new SafeTensorArchive(path);
                    long bytes = assigned.Tensors.Sum(t => t.Length);
                    if (assigned.Tensors.Any(t => !names.Add(t.Name)) ||
                        bytes != PipelinePlanner.StoredBytes(decoder.Shape, job, range) ||
                        bytes != manifest.Weights.Sum(t => t.Slice.Length))
                        throw new InvalidDataException("Native stage includes missing or duplicate weights.");
                    stages.Add(new DecoderStage(stage, assigned, stage.PeakBytes));
                }
                if (names.Count != full.Tensors.Count) throw new InvalidDataException("Incomplete native assignment.");
                await using var pipeline = new DecoderPipeline(stages);
                var results = new List<PredictedToken>();
                await foreach (var token in pipeline.GenerateAsync([1, 21, 12, 3, 26], 3)) results.Add(token);
                return results.ToArray();
            }
        }
        finally { root.Delete(true); }

        static void Compare(PredictedToken[] a, PredictedToken[] b)
        {
            if (a.Length != 3 || a.Length != b.Length ||
                a.Zip(b).Any(x => x.First.Id != x.Second.Id || Math.Abs(x.First.Score - x.Second.Score) > 1e-4))
                throw new InvalidDataException("Packed projections or causal cache differ after partitioning.");
        }
    }

    internal static void WriteModel(DirectoryInfo root, bool visual = false, bool quantizeActivations = true,
        bool quantizeHead = false, int width = 32)
    {
        if (width <= 0 || width % 32 != 0) throw new ArgumentOutOfRangeException(nameof(width));
        var text = new GatedTextGeometry(4, width, checked(width * 2), width / 16, width / 32, 16, 64, 256, 3,
            ["sliding_attention", "sliding_attention", "sliding_attention", "full_attention"],
            [5000, 5000, 5000, 0], 1e-5, 1e-8, 3.87, .2, 20, "silu", false, false, 1, null);
        const ProjectionStorage plain = ProjectionStorage.NvFp4Vector;
        var scaled = quantizeActivations ? ProjectionStorage.NvFp4WithInput : plain;
        var layer = new GatedLayerStorage(plain, plain, plain, plain, plain, scaled, scaled, scaled);
        var storage = new GatedStorage(plain, quantizeHead ? scaled : plain,
            Enumerable.Repeat(layer, text.NumHiddenLayers).ToArray(), "BF16");
        var shape = text.Shape with { Gated = storage };
        string file = Path.Combine(root.FullName, "model.safetensors");
        var geometry = new GatedDecoderGeometry(text);
        IEnumerable<TensorShape> shapes = WeightLayout.ForStage(shape, new(0, text.NumHiddenLayers), false);
        if (visual)
        {
            geometry = geometry with
            {
                VisionConfig = new(2, 32, 64, 2, 2, 2, 2, 2, 2, "gelu", 1e-5,
                    new(10000, "axial"), ["window_attention", "full_attention"]),
                ImageTokenId = 60, VideoTokenId = 61, OutHiddenSize = 128,
                ProjectorHiddenSize = 32, ProjectorHiddenAct = "gelu"
            };
            shapes = shapes.Concat(VisionWeights(geometry));
        }
        var slices = shapes
            .Select(t => new WeightSlice(t.Name, file, 0, t.StorageBytes(4), t.StorageType!, t.Dimensions)).ToArray();
        using var target = File.Create(file);
        target.Write(HubClient.CompactHeader(slices));
        var random = new Random(7331);
        foreach (var item in slices)
        {
            byte[] data = new byte[item.Length];
            if (item.Name.StartsWith("model.vision_", StringComparison.Ordinal))
                VisualData(item, data, random);
            else if (item.DType == "U8") random.NextBytes(data);
            else if (item.DType == "F8_E4M3") data.AsSpan().Fill(0x38);
            else if (item.DType == "F32") BinaryPrimitives.WriteSingleLittleEndian(data,
                item.Name.EndsWith(".input_scale", StringComparison.Ordinal) ? .002f : .03f);
            else if (item.Name == GatedDecoderGeometry.Language + "norm.weight")
                for (int i = 0; i < data.Length; i += 2)
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i), 0x3f80);
            target.Write(data);
        }
        File.WriteAllBytes(Path.Combine(root.FullName, "config.json"),
            JsonSerializer.SerializeToUtf8Bytes(geometry, ModelJson));
        var vocab = Enumerable.Range(0, text.VocabSize).ToDictionary(i => i == 0 ? "[UNK]" : $"v{i}", i => i);
        File.WriteAllBytes(Path.Combine(root.FullName, "tokenizer.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.0", pre_tokenizer = new { type = "Whitespace" },
            model = new { type = "WordLevel", unk_token = "[UNK]", vocab }
        }));
    }
}
