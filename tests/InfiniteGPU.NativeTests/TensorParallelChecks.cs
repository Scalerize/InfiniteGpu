using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.HubTests;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

/// <summary>Full checkpoint versus private per-rank archives and the real wire codec.
/// Deterministic generated weights exercise biases, sharing KV heads and unaligned FFN cuts.</summary>
internal static partial class TensorParallelChecks
{
    internal static async Task VerifyAsync()
    {
        set_num_threads(1);
        var llama = new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 1, HiddenSize = 48, IntermediateSize = 79,
            NumAttentionHeads = 6, NumKeyValueHeads = 3, MaxPositionEmbeddings = 64,
            VocabSize = 97, AttentionBias = true, MlpBias = true
        };
        var job = new Workload(32, 3, ConcurrentSequences: 2, InferenceOnly: true);
        long count = Tensor.TotalCount, bytes = CpuStorage.LiveBytes;
        VerifyMalformedRoutes();
        VerifyWideProjection();
        VerifyMalformedSelections();
        await VerifyModelAsync(llama, job, faults: true);
        await VerifyModelAsync(llama with
        {
            OriginalMaxPositionEmbeddings = 9, PartialRotaryFactor = .75,
            RopeScaling = JsonSerializer.SerializeToElement(new
            {
                type = "longrope", short_factor = new double[] { 1, 1.1, 1.2 }, long_factor = new double[] { 1.5, 2, 2.1 }
            })
        }, job with { AttentionPageTokens = 2 }, splitVocabulary: true);
        await VerifyModelAsync(llama with
        {
            ModelType = "qwen3", NumHiddenLayers = 3, NumKeyValueHeads = 1, TieWordEmbeddings = true,
            AttentionBias = false, MlpBias = false, SlidingWindow = 4,
            LayerTypes = ["sliding_attention", "full_attention", "sliding_attention"]
        }, job with { StreamWeights = true, ReturnToEmbedding = true }, splitVocabulary: true);
        await VerifyModelAsync(llama with { ModelType = "qwen2", NumHiddenLayers = 2, AttentionBias = false },
            job with { WeightBytes = 2, AttentionPageTokens = 2 });
        await VerifyModelAsync(llama with
        {
            ModelType = ResidualNormalization.Implementation, NumHiddenLayers = 2,
            AttentionBias = false, MlpBias = false, HiddenAct = "gelu", SlidingWindow = 5,
            LayerTypes = ["full_attention", "sliding_attention"],
            Residuals = new(true, "gelu", 1.75, .85, 2048, null, true, 5, 6)
        }, job with { AttentionPageTokens = 4 });
        var absolute = llama with
        {
            ModelType = "gpt2", NumHiddenLayers = 2, NumKeyValueHeads = 6,
            Absolute = new("stack.", "gelu_new"), TieWordEmbeddings = true
        };
        await VerifyModelAsync(absolute, job, splitVocabulary: true);
        await VerifyModelAsync(absolute with { TieWordEmbeddings = false }, job with { StreamWeights = true },
            splitVocabulary: true);
        await VerifyModelAsync(absolute with { NumAttentionHeads = 1, NumKeyValueHeads = 1 },
            job with { AttentionPageTokens = 3, StreamWeights = true }, splitVocabulary: true);
        await VerifyModelAsync(absolute, job with { StreamWeights = true }, splitVocabulary: true, retain: true);
        await VerifyModelAsync(llama with { NumAttentionHeads = 1, NumKeyValueHeads = 1 },
            job with { AttentionPageTokens = 2 });
        await VerifyModelAsync(llama with { NumAttentionHeads = 2, NumKeyValueHeads = 1 },
            job with { StreamWeights = true }, splitVocabulary: true);
        var aligned = llama with { HiddenSize = 192, IntermediateSize = 288 };
        await VerifyHybridAsync(aligned, job);
        var gguf = Encoded(aligned, null);
        await VerifyModelAsync(gguf, job, splitVocabulary: true);
        await VerifyModelAsync(gguf, job with { StreamWeights = true });
        await VerifyModelAsync(Encoded(aligned with { TieWordEmbeddings = true }, null), job, splitVocabulary: true);
        await VerifyModelAsync(gguf, job with { StreamWeights = true }, splitVocabulary: true, retain: true);
        foreach (var order in new[] { PackingOrder.Gptq, PackingOrder.AwqGemm, PackingOrder.GptqIndexV2 })
            await VerifyModelAsync(Encoded(aligned, order), job with { StreamWeights = order != PackingOrder.Gptq });
        foreach (var format in new[] { ProjectionStorage.Float, ProjectionStorage.MxFp8, ProjectionStorage.NvFp4WithInput })
        {
            var text = new GatedTextGeometry(2, 192, 288, 6, 3, 32, 97, 64, 5,
                ["full_attention", "sliding_attention"], [10000, 0], 1e-5, 1e-6, 1.3, 1.5, 4, "silu",
                false, false, null, null);
            var layer = new GatedLayerStorage(format, format, format, format, format, format, format, format);
            var config = aligned with
            {
                ModelType = GatedDecoderGeometry.Implementation, NumHiddenLayers = text.NumHiddenLayers,
                MlpBias = false, AttentionBias = false, LayerTypes = text.LayerTypes, SlidingWindow = text.SlidingWindow,
                RmsNormEps = text.RmsNormEps, Gated = text, ProjectionStorage = new(format, format, [layer, layer], "F32")
            };
            await VerifyModelAsync(config, job with { AttentionPageTokens = 2 }, splitVocabulary: true);
            if (format == ProjectionStorage.Float)
                await VerifyModelAsync(config, job with { WeightBytes = 2 });
            if (format == ProjectionStorage.NvFp4WithInput)
                await VerifyModelAsync(config with
                {
                    NumAttentionHeads = 1, NumKeyValueHeads = 1, HeadDim = 192,
                    Gated = text with { NumAttentionHeads = 1, NumKeyValueHeads = 1, HeadDim = 192 }
                }, job with { StreamWeights = true }, splitVocabulary: true);
        }
        foreach (int heads in new[] { 6, 2, 1 })
        {
            bool sparse = heads == 2;
            var config = aligned with
            {
                ModelType = sparse ? ExpertGeometry.Implementation : LatentAttentionGeometry.Implementation,
                NumHiddenLayers = 2, NumAttentionHeads = heads, NumKeyValueHeads = heads, HeadDim = 32,
                AttentionBias = !sparse, MlpBias = false, Tower = new("model.", "lm_head.weight"),
                Latent = new(heads == 6 ? 0 : 24, 16, 24, 8, 16, heads != 1, null, "ff", false, null),
                Experts = sparse ? new(6, 2, 144, 72, "de", ExpertPacking.Separate, true, "silu") : null
            };
            var codes = WeightLayout.Enumerate(config.Shape, new(0, 2), false).Select(_ => (byte)GgmlType.F32);
            config = config with { Storage = new(codes.ToArray(), false, false) };
            await VerifyModelAsync(config, job with
            {
                StreamWeights = sparse, AttentionPageTokens = heads == 6 ? 0 : 2
            }, splitVocabulary: true);
            if (sparse)
                await VerifyModelAsync(config, job with { StreamWeights = true, WeightBytes = 2 }, splitVocabulary: true);
            if (heads != 1)
                await VerifyModelAsync(config with
                {
                    RopeScaling = JsonSerializer.SerializeToElement(new
                    {
                        type = "yarn", factor = 40, original_max_position_embeddings = 8,
                        beta_fast = 32, beta_slow = 1, mscale = 1, mscale_all_dim = .707
                    })
                }, job with { StreamWeights = sparse, AttentionPageTokens = sparse ? 2 : 0 }, splitVocabulary: true);
            if (heads != 6)
                await VerifyDirectoryAsync(config with
                {
                    Latent = config.Latent with { Index = new(3, 16, 1, 3), Pattern = "is", IndexInterleave = true }
                }, job with { StreamWeights = sparse, AttentionPageTokens = sparse ? 2 : 0 });
            string pattern = heads switch { 6 => "ff", 2 => "is", _ => "fiss" };
            await VerifyDirectoryAsync(config with
            {
                NumHiddenLayers = pattern.Length,
                Latent = config.Latent with
                {
                    Index = heads == 6 ? null : new(2, 16, 1, 3), Pattern = pattern,
                    Loop = new(heads == 1 ? 1 : 0, heads == 1 ? 1 : 2, 3, 4, "model.loop_damp_gates.")
                }
            }, job with { StreamWeights = sparse, AttentionPageTokens = sparse ? 2 : 0 });
        }
        await VerifyDeltaAsync(aligned, job);
        await VerifyConditionalAsync(aligned);
        await VerifySelectiveAsync(aligned, job);
        foreach (var layout in Enum.GetValues<ExpertPacking>())
        {
            bool ggml = layout is ExpertPacking.Numbered or ExpertPacking.Stacked;
            bool correction = layout == ExpertPacking.FusedGateUp;
            var sparse = aligned with
            {
                ModelType = ExpertGeometry.Implementation, NumHiddenLayers = 2,
                AttentionBias = false, MlpBias = false,
                Experts = new(6, 2, ggml ? 288 : 144, ggml ? 0 : 72, "ed", layout, true, "silu",
                    SparsePrefix: layout == ExpertPacking.Numbered, WeightSuffix: !correction, Scale: 1.25)
                {
                    Sigmoid = correction, CorrectionBias = correction, SharedAdditive = correction,
                    Groups = 2, SelectedGroups = 1, FloatRouter = correction
                }
            };
            if (ggml) sparse = Encoded(sparse, null);
            else
            {
                var codes = WeightLayout.Enumerate(sparse.Shape, new(0, 2), false).Select(_ => (byte)GgmlType.F32);
                sparse = sparse with { Storage = new(codes.ToArray(), false, false) };
            }
            await VerifyModelAsync(sparse, job with
            {
                StreamWeights = layout is ExpertPacking.Numbered or ExpertPacking.FusedGateUp,
                WeightBytes = layout == ExpertPacking.Separate ? 2 : 4
            }, splitVocabulary: true);
            if (layout == ExpertPacking.Separate)
            {
                await VerifyModelAsync(sparse, job, splitVocabulary: true);
                await VerifyModelAsync(sparse, job with { StreamWeights = true, WeightBytes = 2 }, splitVocabulary: true);
            }
        }
        if (CpuStorage.LiveBytes != bytes || Tensor.TotalCount != count)
            throw new InvalidDataException($"Leaked {CpuStorage.LiveBytes - bytes} bytes, {Tensor.TotalCount - count} tensors.");
    }

    private static void VerifyWideProjection()
    {
        using var scope = NewDisposeScope();
        using var guard = inference_mode();
        using var generator = new Generator(917, CPU);
        const int width = 1024, rows = PipelinePlanner.ConversionBufferBytes / sizeof(float) / width + 7;
        var features = randn([4, width], generator: generator).to_type(ScalarType.BFloat16);
        var bias = randn([rows], generator: generator).to_type(ScalarType.BFloat16);
        var source = randn([rows, width], generator: generator).mul_(.03f);
        var weights = source.to_type(ScalarType.BFloat16);
        var expected = nn.functional.linear(features.to_type(ScalarType.Float32), weights.to_type(ScalarType.Float32),
            bias.to_type(ScalarType.Float32));
        Compare(new(weights));
        var path = Path.GetTempFileName();
        try
        {
            foreach (bool transpose in new[] { false, true })
            {
                var matrix = transpose ? source.t().contiguous() : source;
                File.WriteAllBytes(path, matrix.bytes);
                using var reader = new DenseMatrixRows(new("o_proj.weight", path, 0, matrix.bytes.Length, "F32", matrix.shape));
                Compare(new(reader, transpose));
            }
        }
        finally { File.Delete(path); }

        void Compare(FrozenMatrix matrix)
        {
            var actual = matrix.PartialSum(features, bias, default);
            float delta = (actual - expected).abs().max().item<float>();
            if (actual.dtype != ScalarType.Float32 || !float.IsFinite(delta) || delta > .00001f)
                throw new InvalidDataException($"Premature rounding of an attention contribution: {delta}.");
        }
    }

    private static async Task VerifySelectiveAsync(DecoderConfig model, Workload job)
    {
        foreach (var (states, normalized, bias, precision, stream) in new[]
        {
            (7, true, true, 4, false), (101, false, false, 4, true),
            (16, false, true, 2, false), (8, true, false, 2, true)
        })
        {
            var config = model with
            {
                ModelType = SelectiveStateGeometry.Implementation, NumHiddenLayers = 2,
                NumAttentionHeads = 0, NumKeyValueHeads = 0, HeadDim = 0,
                AttentionBias = false, MlpBias = false, TieWordEmbeddings = stream,
                StateSpace = new("backbone.", states, 9, 3, bias, !bias, normalized)
            };
            var codes = WeightLayout.Enumerate(config.Shape, new(0, 2), false).Select(_ => (byte)GgmlType.F32);
            config = config with { Storage = new(codes.ToArray(), false, false) };
            await VerifyModelAsync(config, job with
            {
                StreamWeights = stream, WeightBytes = precision, ReturnToEmbedding = stream
            }, splitVocabulary: bias || precision == 2);
        }
    }

    private static async Task VerifyDeltaAsync(DecoderConfig model, Workload job)
    {
        // Qwen-style raw exports use consecutive value groups. Converted GGUF can
        // store the very same value heads in tiled order across the key heads.
        foreach (var (heads, raw, joint, grouped, moe) in new[]
        {
            (6, true, false, false, false), (6, true, true, true, false),
            (2, true, false, true, true), (1, true, false, false, false),
            (6, false, true, false, false), (6, false, false, false, false)
        })
        {
            int keys = Math.Min(3, heads);
            var delta = new DeltaGeometry("ra", keys, keys * 2, 32, 3, 16, joint, joint || grouped)
            {
                RawParameters = raw, GroupedProjections = grouped, ChannelsLast = raw && joint,
                SigmoidGate = moe, Prefix = raw ? "model.language_model." : "model."
            };
            var config = model with
            {
                ModelType = moe ? ExpertGeometry.Implementation : "qwen3", NumHiddenLayers = 2,
                NumAttentionHeads = heads, NumKeyValueHeads = keys, HeadDim = 32,
                AttentionBias = false, MlpBias = false, Delta = delta,
                Experts = moe ? new(6, 2, 144, 72, "ed", ExpertPacking.Separate, true, "silu", QueryKeyNorm: true) : null
            };
            var codes = WeightLayout.Enumerate(config.Shape, new(0, 2), false).Select(t =>
                (byte)(!raw && t.Dimensions is [_, var columns] && columns % 32 == 0 ? GgmlType.Q8_0 : GgmlType.F32));
            config = config with { Storage = new(codes.ToArray(), false, !raw) };
            await VerifyModelAsync(config, job with
            {
                StreamWeights = !joint, AttentionPageTokens = joint ? 0 : 2
            }, splitVocabulary: true);
            if (moe)
                await VerifyModelAsync(config, job with { WeightBytes = 2 }, splitVocabulary: true);
            if (raw)
                await VerifyDirectoryAsync(config with
                {
                    Delta = delta with { Pattern = "ri", Index = new(2, 16, 2, 5) }
                }, job with { StreamWeights = !joint, AttentionPageTokens = joint ? 0 : 2 });
            if (raw && !joint)
            {
                var lexical = heads == 6 ? null : new PerLayerEmbedding([0, 1], 3, 2, 64, 3, 160, 2, 1);
                await VerifyDirectoryAsync(config with
                {
                    Delta = delta with
                    {
                        Streams = new(3, 16, lexical), Pattern = moe ? "ri" : "ra",
                        Index = moe ? new(2, 16, 2, 5) : null
                    }
                }, job with { StreamWeights = heads != 6, AttentionPageTokens = heads == 1 ? 0 : 2 });
            }
        }
    }

    private static Task VerifyDirectoryAsync(DecoderConfig model, Workload job)
    {
        model = model with { Storage = null };
        var codes = WeightLayout.Enumerate(model.Shape, new(0, model.NumHiddenLayers), false)
            .Select(t => (byte)(t.StorageType == "I64" ? GgmlType.I64 : GgmlType.F32));
        return VerifyModelAsync(model with { Storage = new(codes.ToArray(), false, false) }, job, splitVocabulary: true);
    }

    private static void VerifyMalformedSelections()
    {
        var index = new GroupedKeyIndex(2, 16, 2, 5);
        index.ValidateSelection(0, 5, null);
        index.ValidateSelection(4, 3, [0, 2, 1, 2]);
        foreach (int[]? invalid in new int[]?[] { null, [], [0], [1, 1], [1, 0], [0, 3], [-1, 0], [0, 1, 1, 2] })
        {
            try { index.ValidateSelection(5, 1, invalid); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Malformed sparse selections passed validation.");
        }
    }

    private static void VerifyMalformedRoutes()
    {
        var experts = new ExpertGeometry(4, 2, 128, 0, "e", ExpertPacking.Separate, true, "silu");
        int half = BitConverter.SingleToInt32Bits(.5f);
        DecoderPayload.ValidateRoutes(experts, 1, [1, 3, half, half]);
        Reject([1, 4, half, half]);
        Reject([2, 2, half, half]);
        Reject([0, 1, half, BitConverter.SingleToInt32Bits(float.NaN)]);
        Reject([0, 1, half, BitConverter.SingleToInt32Bits(-1)]);
        Reject([0, 1]);

        void Reject(int[] routes)
        {
            try { DecoderPayload.ValidateRoutes(experts, 1, routes); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("A malformed expert route was accepted.");
        }
    }

    private static DecoderConfig Encoded(DecoderConfig model, PackingOrder? order)
    {
        var weights = WeightLayout.ForStage(model.Shape, new(0, model.NumHiddenLayers), false).ToArray();
        int n = weights.Length;
        var codes = Enumerable.Repeat((byte)GgmlType.F32, n).ToArray();
        var packing = order == null ? null : new PackingTable(new byte[n], new int[n]) { Orders = new byte[n] };
        for (int i = 0; i < n; ++i)
        {
            if (weights[i].Dimensions.Length < 2) continue;
            if (packing == null) codes[i] = (byte)GgmlType.Q8_0;
            else if (weights[i].Name.StartsWith(model.Shape.LayerPrefix, StringComparison.Ordinal))
            {
                packing.Bits[i] = 4;
                packing.Groups[i] = 32;
                packing.Orders![i] = (byte)order!.Value;
            }
        }
        return model with { Storage = new(codes, order == null, order == null) { Packing = packing } };
    }

    private static async Task VerifyModelAsync(DecoderConfig model, Workload job, bool faults = false,
        bool splitVocabulary = false, bool retain = false)
    {
        model.Validate();
        await VerifyRanksAsync(model, job, faults, splitVocabulary, retain);
        if (model.Latent == null && model.CrossAttention == null && model.Hybrid?.Feedback == null)
            await VerifyRanksAsync(model, job with { AdapterRank = 3 }, false, splitVocabulary, retain);
    }

    private static async Task VerifyRanksAsync(DecoderConfig model, Workload job, bool faults,
        bool splitVocabulary, bool retain)
    {
        int layers = model.NumHiddenLayers, groups = model.Shape.KeyValueHeads;
        int[] heads = model.NumAttentionHeads switch
        {
            0 => [0, 0, 0, 0],
            1 => [0, 1, 1, 1],
            2 => [0, 1, 2, 2],
            6 when model.Delta != null => [0, 2, 4, 6],
            _ => groups == 1 ? [0, 1, 3, 6] : [0, 1, 2, 6]
        };
        int[] neurons = model.Storage == null && model.Gated == null && model.Hybrid == null
            ? [0, 13, 42, model.IntermediateSize] : [0, 32, 128, model.IntermediateSize];
        int[] tokens = splitVocabulary ? [0, 11, 45, model.VocabSize] : [0, 0, 0, 0];
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Tensor-");
        try
        {
            var definition = new StageDefinition(model, job, new(0, layers));
            var archive = Write(root.FullName, definition);
            int version = job.AdapterRank == 0 ? 0 : 7;
            var checkpoint = version == 0 ? null : GenerateAdapter(definition);
            var serial = new DecoderStage(definition, archive, definition.PeakBytes);
            await using var baseline = new DecoderPipeline([serial], version);
            if (checkpoint != null) serial.TransferCheckpoint(new MemoryStream(checkpoint), version, true, default);
            var ranks = new List<WireRank>();
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    int firstKey = groups == 0 ? 0 : heads[i] * groups / model.NumAttentionHeads;
                    int lastKey = groups == 0 ? -1 : (heads[i + 1] - 1) * groups / model.NumAttentionHeads;
                    var slice = new TensorSlice(i, 3, heads[i], heads[i + 1] - heads[i], firstKey, lastKey - firstKey + 1,
                        neurons[i], neurons[i + 1] - neurons[i])
                        { FirstToken = tokens[i], TokenCount = tokens[i + 1] - tokens[i] };
                    var retention = retain ? new ProjectionRetention(new(i switch
                    {
                        0 => 'f', 1 => 'a', _ => '1'
                    }, layers), i != 1) : null;
                    var rank = definition with { Layers = definition.Layers with { Slice = slice, SliceRetention = retention } };
                    var path = root.CreateSubdirectory($"worker-{i}").FullName;
                    await SafeTensorArchive.StageAsync(archive, rank, path, default);
                    var part = new SafeTensorArchive(path);
                    if (part.Tensors.Sum(t => t.Length) >= archive.Tensors.Sum(t => t.Length) ||
                        i != 0 && (part.Contains(WeightLayout.Tokens(model.Shape)) != (splitVocabulary && model.Shape.Tied) ||
                            !model.Shape.Tied && part.Contains(model.Hybrid?.Head ?? model.Shape.HeadName) != splitVocabulary ||
                            part.Tensors.Any(t => t.Name.EndsWith("down_proj.bias") || t.Name.EndsWith("o_proj.bias") ||
                                t.Name.EndsWith("c_proj.bias") || t.Name.EndsWith("wpe.weight") || t.Name.Contains(".indexer.") ||
                                t.Name.Contains("loop_damp_gates.") || t.Name.Contains("hyper_connection") ||
                                t.Name.Contains(".ple.") ||
                                t.Name.EndsWith(".gate.weight") || t.Name.EndsWith(".gate.e_score_correction_bias"))))
                        throw new InvalidDataException("A provider received unassigned tensors.");
                    ranks.Add(new(new DecoderStage(rank, part, rank.PeakBytes)));
                    if (checkpoint != null) await RestoreRankAsync(ranks[^1].Stage, checkpoint, version);
                }
                await using var pipeline = new DecoderPipeline(ranks, version);
                if (faults) await ExerciseFailuresAsync(ranks, pipeline);
                if (model.CrossAttention != null)
                {
                    await CompareConditionalAsync(serial, baseline, ranks, pipeline);
                    return;
                }
                int[] ids = [8, 41, 52, 33, 1, 8, 7, 45, 80];
                var expected = await GenerateAsync(baseline, ids);
                var actual = await GenerateAsync(pipeline, ids);
                if (!faults)
                {
                    var assignment = new ClusterJob(Guid.NewGuid(), new HubRevision(RepositoryFixture.Repository,
                        RepositoryFixture.Revision, false, model), job, ranks.Select(r => r.Definition.Layers).ToArray(),
                        actual.Count, 0, 0, 0, 1 << 20, Resume: version != 0);
                    if (version != 0) ValidateResume(assignment);
                    var usage = new GenerationUsage(ids.Length, [actual.Count], ["length"], [ids.Length]);
                    var replay = ContextReplay.For(model.Shape, job, ids.Length, actual.Count);
                    var calls = TensorCalls.Measure(assignment, usage,
                        1 + (ids.Length - 1) / job.ChunkTokens + actual.Count + replay.Calls, actual.Count);
                    if (ranks.Any(r => r.Calls != calls.For(r.Definition.Layers.Slice!)))
                        throw new InvalidDataException("Unexpected causal tensor call count.");
                    long extra = TensorCalls.AttentionExtraBytes(model.Shape, job) *
                        (ids.Length + actual.Count - 1 + replay.Positions);
                    if (ranks.Any(r => r.AttentionExtraBytes != (r.Definition.Layers.Slice!.Heads == 0 ? 0 : extra)))
                        throw new InvalidDataException("Unexpected precision for the attention contribution.");
                }
                float max = 0;
                for (int i = 0; i < expected.Count; ++i) Compare(expected[i], actual[i]);
                int[][] prompts = [ids, [4, 17], [9, 21, 21, 5, 0]];
                var batch = new Dictionary<(int Sequence, int Position), PredictedToken>();
                await foreach (var row in baseline.GenerateBatchAsync(prompts, 4))
                    batch.Add((row.Sequence, row.Position), row.Token);
                await foreach (var row in pipeline.GenerateBatchAsync(prompts, 4))
                {
                    if (!batch.Remove((row.Sequence, row.Position), out var token))
                        throw new InvalidDataException("Unexpected tensor batch position.");
                    Compare(token, row.Token);
                }
                if (batch.Count != 0 || ranks.Any(rank => rank.Active != 0))
                    throw new InvalidDataException("Incomplete tensor output or unreleased KV state.");
                if (ranks.Skip(1).Any(rank => rank.ProjectionCalls != (splitVocabulary ? 17 : 0)))
                    throw new InvalidDataException("Unexpected vocabulary projection count.");
                string storage = model.Storage?.Packing?.Orders is { } orders ? ((PackingOrder)orders.Max()).ToString()
                    : model.Storage?.IsGguf == true ? "GGUF" : model.ProjectionStorage?.Head.ToString() ?? "dense";
                string family = model.Delta is { } delta ? $"Delta(joint={delta.JointProjection},grouped={delta.GroupedProjections})"
                    : model.Latent != null ? "MLA" : model.ModelType;
                if (model.Latent?.Loop != null) family += " loop";
                if (model.Delta?.Streams != null) family += " streams";
                if (version != 0) family += " LoRA";
                if (TensorSelection.For(model.Shape) is { } index)
                {
                    long bytes = index.GenerationBytes(model.Shape, job, ids.Length, actual.Count) +
                        prompts.Sum(prompt => index.GenerationBytes(model.Shape, job, prompt.Length, 4));
                    if (bytes <= 0 || ranks.Any(rank => rank.SelectionBytes != (rank.Definition.Layers.Slice!.Heads == 0 ? 0 : bytes)))
                        throw new InvalidDataException("Indexed attention transferred the wrong number of selections.");
                    family += " indexed";
                }
                Console.WriteLine($"PASS {family} {model.Experts?.Packing.ToString() ?? storage} {layers}L, " +
                    $"3 ranks, {model.NumAttentionHeads} heads, {job.WeightBytes * 8}-bit, stream={job.StreamWeights}, vocab={splitVocabulary}, " +
                    $"pages={job.AttentionPageTokens}, retain={retain}, max score error {max:G6}.");

                void Compare(PredictedToken full, PredictedToken split)
                {
                    float difference = Math.Abs(full.Score - split.Score);
                    max = Math.Max(max, difference);
                    // A BF16 partial projection is rounded before the cross-rank sum.
                    float tolerance = job.WeightBytes == 2 ? Math.Max(.03f, Math.Abs(full.Score) / 64) : .00005f;
                    if (full.Id != split.Id || !float.IsFinite(difference) || difference > tolerance)
                        throw new InvalidDataException($"Tensor mismatch {model.ModelType}: {full} versus {split}.");
                }
            }
            finally
            {
                foreach (var rank in ranks) await rank.DisposeAsync();
            }
        }
        finally { root.Delete(true); }
    }

    private static async Task<List<PredictedToken>> GenerateAsync(DecoderPipeline pipeline, int[] ids)
    {
        var result = new List<PredictedToken>();
        await foreach (var token in pipeline.GenerateAsync(ids, 5)) result.Add(token);
        if (result.Count != 5) throw new InvalidDataException("Incomplete tensor generation.");
        return result;
    }

    private static async Task ExerciseFailuresAsync(List<WireRank> ranks, DecoderPipeline pipeline)
    {
        try
        {
            _ = new DecoderPipeline(ranks.Take(2));
            throw new Exception("Incomplete group was accepted.");
        }
        catch (InvalidDataException) { }
        var follower = ranks[1];
        try
        {
            await follower.Stage.RunAsync(new DecoderRequest(DecoderOp.TensorFeedForward, Guid.NewGuid(),
                Activations: new float[follower.Definition.Config.HiddenSize]), default);
            throw new Exception("FFN ran before attention.");
        }
        catch (InvalidOperationException) { }
        follower.CorruptNext = true;
        try
        {
            await GenerateAsync(pipeline, [7, 8, 9]);
            throw new Exception("Non-finite contribution was accepted.");
        }
        catch (ArithmeticException) { }
        using var stop = new CancellationTokenSource();
        follower.Cancel = stop;
        try
        {
            await foreach (var _ in pipeline.GenerateAsync([5, 6], 1, stop.Token))
                throw new Exception("Cancelled tensor group produced output.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (ranks.Any(rank => rank.Active != 0)) throw new InvalidDataException("Session leaked after tensor failure.");
    }

    private sealed class WireRank(DecoderStage stage) : IDecoderStage
    {
        private readonly HashSet<Guid> _active = [];
        private bool _testedReplay;
        internal DecoderStage Stage => stage;
        public StageDefinition Definition => stage.Definition;
        internal bool CorruptNext { get; set; }
        internal CancellationTokenSource? Cancel { get; set; }
        internal int Active => _active.Count;
        internal int ProjectionCalls { get; private set; }
        internal long SelectionBytes { get; private set; }
        internal long AttentionExtraBytes { get; private set; }
        internal int Calls { get; private set; }
        internal int SourceCalls { get; private set; }

        public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            bool compact = Definition.Workload.WeightBytes == 2;
            var received = DecoderCodec.ReadRequest(DecoderCodec.Encode(request, compact));
            Calls++;
            if (request.Op == DecoderOp.Source) SourceCalls++;
            if (!Definition.First)
            {
                DecoderPayload.ValidateFollower(Definition, received);
                if (received.Op == DecoderOp.TensorProject) ProjectionCalls++;
                await Task.Yield();
            }
            if (request.Op == DecoderOp.Release) _active.Remove(request.Session);
            else _active.Add(request.Session);
            var reply = await stage.RunAsync(received, ct);
            if (!_testedReplay && request.Op == DecoderOp.TensorProject)
            {
                try
                {
                    await stage.RunAsync(received, ct);
                    throw new InvalidDataException("A vocabulary projection was replayed.");
                }
                catch (InvalidOperationException) { _testedReplay = true; }
            }
            if (request.Op == DecoderOp.TensorAttention)
            {
                if (compact && !ActivationCodec.CanPack(reply.Activations))
                    AttentionExtraBytes += (long)reply.Activations!.Length * sizeof(ushort);
                var ids = Definition.First ? reply.LookupRows : received.LookupRows;
                SelectionBytes += (long)(ids?.Length ?? 0) * sizeof(int);
                if (!Definition.First && reply.LookupRows != null)
                    throw new InvalidDataException("Only a leader may return sparse selections.");
                Cancel?.Cancel();
                Cancel = null;
                if (CorruptNext)
                {
                    reply.Activations![0] = float.NaN;
                    CorruptNext = false;
                }
            }
            return DecoderCodec.ReadReply(DecoderCodec.Encode(reply, compact: compact));
        }

        public ValueTask DisposeAsync() => stage.DisposeAsync();
    }

    private static SafeTensorArchive Write(string directory, StageDefinition definition)
    {
        string path = Path.Combine(directory, "model.safetensors");
        var shape = definition.Config.Shape;
        var tensors = WeightLayout.ForStage(shape, definition.Layers, definition.Workload.ReturnToEmbedding).ToArray();
        var weights = tensors.Select(t => new WeightSlice(t.Name, path, 0, t.StorageBytes(4),
            t.StorageType ?? "F32", t.Dimensions)).ToArray();
        using (var file = File.Create(path))
        {
            file.Write(HubClient.CompactHeader(weights));
            var random = new Random(72611);
            for (int index = 0; index < weights.Length; ++index)
            {
                var weight = weights[index];
                if ((shape.Gated != null || shape.Hybrid?.Compressed == true) && weight.DType is "U8" or "F8_E4M3")
                {
                    var fields = new byte[weight.Length];
                    if (weight.Name.EndsWith(".weight_scale_inv")) fields.AsSpan().Fill(124);
                    else if (weight.Name.EndsWith(".weight_scale")) fields.AsSpan().Fill(0x38);
                    else if (weight.DType == "U8") random.NextBytes(fields);
                    else
                        for (int i = 0; i < fields.Length; ++i)
                            fields[i] = (byte)(random.Next(32, 54) | (random.Next(2) << 7));
                    file.Write(fields);
                    continue;
                }
                if (weight.DType == "U8")
                {
                    var type = tensors[index].Encoding!.Value;
                    var block = GgmlBlock.For(type);
                    var codes = new byte[weight.Length];
                    var expected = new float[block.Elements];
                    for (int i = 0; i < codes.Length; i += block.Bytes)
                        GgmlFixture.Pack(type, random, codes.AsSpan(i, block.Bytes), expected);
                    file.Write(codes);
                    continue;
                }
                if (weight.DType == "I32")
                {
                    var codes = new byte[weight.Length];
                    if (weight.Name.EndsWith(".g_idx"))
                    {
                        var values = MemoryMarshal.Cast<byte, int>(codes);
                        for (int i = 0; i < values.Length; ++i) values[i] = random.Next(values.Length / 32);
                    }
                    else random.NextBytes(codes);
                    file.Write(codes);
                    continue;
                }
                if (weight.DType == "I64")
                {
                    var lexical = shape.Delta!.Streams!.Lexical!;
                    var values = new long[weight.Length / sizeof(long)];
                    int rows = lexical.Rows / lexical.Heads;
                    for (int i = 0; i < values.Length; ++i)
                        values[i] = weight.Name.EndsWith("layer_multipliers") ? 2 * i + 1 :
                            weight.Name.EndsWith("ngram_heads_offsets") ? i * rows : rows;
                    file.Write(MemoryMarshal.AsBytes(values.AsSpan()));
                    continue;
                }
                var data = new float[weight.Length / 4];
                var center = weight.Dimensions.Length == 1 && weight.Name.EndsWith("weight") &&
                    shape.Residuals?.UnitOffset != true ? 1f : 0f;
                bool scales = weight.Name.EndsWith(".scales");
                for (int i = 0; i < data.Length; ++i)
                    data[i] = scales ? random.NextSingle() * .007f : center + (random.NextSingle() - .5f) * .2f;
                if (weight.Name.EndsWith(".weight_scale_2")) data[0] = .03f;
                if (weight.Name.EndsWith(".input_scale")) data[0] = .002f;
                file.Write(MemoryMarshal.AsBytes(data.AsSpan()));
            }
        }
        return new SafeTensorArchive(directory);
    }
}
