using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.HubTests;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Exercise the offline leases from HTTP range reads to multi-frame IGPA outputs.
/// The same generated checkpoint runs through both the original and subdivided paths.</summary>
internal static partial class TensorSectionChecks
{
    private const int Width = 96, Expansion = 192, Heads = 3;
    private const string Weights = "model.safetensors", Config = "config.json";
    private static readonly JsonSerializerOptions ModelJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record Geometry(string ModelType, AxialImageGeometry? AxialImage = null)
    {
        public int NumHiddenLayers => 1;
        public int HiddenSize => Width;
        public int NumAttentionHeads => Heads;
        public int IntermediateSize => Expansion;
        public int MaxPositionEmbeddings => 16;
        public string PositionEmbeddingType => ModelType == "bert" ? "relative_key_query" : "absolute";
        public int EncoderLayers => 1;
        public int EncoderAttentionHeads => Heads;
        public int EncoderFfnDim => Expansion;
        public int NumLayers => 1;
        public int NumHeads => Heads;
        [JsonPropertyName("d_model")] public int ModelWidth => Width;
        [JsonPropertyName("d_ff")] public int Inner => Expansion;
        public string FeedForwardProj => "gated-silu";
        public int ImageSize => 4;
        public int PatchSize => 2;
        public int NumFrames => 4;
        public int[]? TubeletSize => ModelType == "vivit" ? [2, 2, 2] : null;
        public PatchImageGeometry? PatchImage => ModelType == "beit"
            ? new("beit.", ImageSize, PatchSize, Width, Expansion, 1, Heads, 2, false, true, true) : null;
        [JsonIgnore] public PatchVideoAttention Time { get; init; } = PatchVideoAttention.Joint;
        public PatchVideoGeometry? PatchVideo => ModelType is "videomae" or "vivit" or "timesformer" ? new(
            ModelType + ".", ModelType == "timesformer" ? Time : PatchVideoAttention.Tubelets,
            ImageSize, NumFrames, ModelType == "timesformer" ? 1 : 2, PatchSize, PatchSize, Width, Expansion, Heads,
            1, 2, ModelType == "videomae") : null;
        public int MaxLength => 6;
        public int NumMelBins => 4;
        public int FrequencyStride => 2;
        public int TimeStride => 2;
        public int MaxSourcePositions => 5;
        public int[] ConvStride => [2];
        public int[] ConvKernel => [3];
        public bool DoStableLayerNorm => true;
        public SpeechEncoderGeometry? SpeechEncoder => ModelType == "whisper" ? new("model.", false, true, true, 4, 0, 0) : null;
        public WaveformGeometry? Waveform => ModelType switch
        {
            "hubert" => new("hubert.", true, true, 0, 0, 0, 4, 2),
            "wavlm" => new("wavlm.", true, true, 8, 24, 0, 4, 2),
            _ => null
        };
    }

    private sealed record Depth(Geometry BackboneConfig)
    {
        public string ModelType => "depth_anything";
        public int PatchSize => 2;
        public int[] ReassembleFactors => [2, 1];
        public int[] NeckHiddenSizes => [16, 16];
        public int HeadHiddenSize => 8;
        public int FusionHiddenSize => 16;
        public int HeadProjectionChannels => 8;
    }

    private static readonly PipelineStage Stem = new(0, 1, 1 << 20, 1 << 20);
    private static readonly PipelineStage Layer = Stem with { First = 1 };
    private static readonly PipelineStage Head = Stem with { First = 2 };
    private static readonly PipelineStage[] Whole = [Stem, Layer, Head];
    private static readonly PipelineStage[] Sections = Split(11);
    private static PipelineStage[] Split(int firstNeurons) =>
    [
        Stem,
        Layer with { Tensor = new(true, 0, 1, Heads) }, Layer with { Tensor = new(true, 1, 2, Heads) },
        Layer with { Tensor = new(false, 0, firstNeurons, Expansion) },
        Layer with { Tensor = new(false, firstNeurons, Expansion - firstNeurons, Expansion) },
        Head
    ];

    internal static async Task VerifyAsync()
    {
        set_num_threads(1);
        ValidateOrder();
        long bytes = CpuStorage.LiveBytes, count = Tensor.TotalCount;
        foreach (string model in new[] { "bert", "distilbert", "mpnet", "vit", "audio-spectrogram-transformer",
            "bart", "t5", "whisper", "hubert", "beit", "videomae", "vivit", "timesformer", "wavlm" })
            await VerifyAsync(model);
        await VerifyAsync("bert", GgmlType.Q8_0);
        await VerifyAsync("timesformer", divided: true);
        await VerifyAsync("dinov3_vit", image: ImageFeedForward.Gated);
        await VerifyAsync("dinov3_vit", image: ImageFeedForward.UpDown);
        await VerifyAsync("dinov2", image: ImageFeedForward.Packed);
        await VerifyAsync("depth_anything", image: ImageFeedForward.Dense);
        foreach (string model in new[] { "bart", "t5", "t5-layer-bias", "clip", "siglip", "xclip" })
            await VerifyTowersAsync(model);
        if (CpuStorage.LiveBytes != bytes || Tensor.TotalCount != count)
            throw new InvalidDataException($"Leaked {CpuStorage.LiveBytes - bytes} bytes, {Tensor.TotalCount - count} tensors.");
    }

    private static void ValidateOrder()
    {
        if (new PipelinePartition(Whole).ValidateStages() != 3 || new PipelinePartition(Sections).ValidateStages() != 3)
            throw new InvalidDataException("A repeated layer advanced the model cursor.");
        Reject([Stem, Sections[2], Sections[3], Sections[4], Head]);
        Reject([Stem, Sections[1], Sections[1], Sections[2], Sections[3], Sections[4], Head]);
        Reject([Stem, Sections[1], Sections[2], Sections[3], Head]);
        Reject([Stem, Sections[3], Sections[4], Head]);
        Reject([Stem, Layer with { Tensor = new(true, 0, int.MaxValue, Heads) }, Head]);

        static void Reject(PipelineStage[] stages)
        {
            try { new PipelinePartition(stages).ValidateStages(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Malformed tensor sections were accepted.");
        }
    }

    private static async Task VerifyAsync(string model, GgmlType? encoding = null, ImageFeedForward? image = null,
        bool divided = false)
    {
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Sections-");
        try
        {
            var source = root.CreateSubdirectory("model");
            bool depth = model == "depth_anything", learned = model != "dinov3_vit";
            string prefix = depth ? "backbone." : model + ".";
            AxialImageGeometry? grid = image == null ? null : new(prefix, prefix + (learned ? "encoder.layer." : "layer."),
                6, 4, 2, 2, Width, Expansion, Heads, 1, 1, 10000, image.Value, true, true, true, false,
                [0, 1], learned, learned ? new(3, 2, false) : null, null);
            var geometry = new Geometry(depth ? "dinov2" : model, grid)
                { Time = divided ? PatchVideoAttention.Divided : PatchVideoAttention.Joint };
            var config = depth ? JsonSerializer.SerializeToUtf8Bytes(new Depth(geometry), ModelJson) :
                JsonSerializer.SerializeToUtf8Bytes(geometry, ModelJson);
            File.WriteAllBytes(Path.Combine(source.FullName, Config), config);
            long total = Write(source, model, encoding, grid, divided);
            var network = PipelineNetwork.FromConfig(JsonSerializer.Deserialize<JsonElement>(config));
            using var hub = new HubClient(new RepositoryFixture(source.FullName));
            var bundle = new PipelineBundle(RepositoryFixture.Repository, RepositoryFixture.Revision,
                "test", model, "test", [new(Config, Config, config.Length, null), new(Weights, Weights, total, null)])
                { Network = network };
            bundle = await hub.MeasureAsync(bundle, new(), default);
            int attention = divided ? Heads * 2 : Heads;
            if (bundle.Layout!.TensorUnits(1, true) != attention || bundle.Layout.TensorUnits(1, false) != Expansion)
                throw new InvalidDataException($"Tensor coverage missing for {model}.");
            var sections = encoding == null ? Sections : Split(64);
            if (divided)
            {
                RejectCrossing(bundle.Layout, 1, Heads);
                VerifyBudget(bundle.Layout);
                sections =
                [
                    Stem,
                    Layer with { Tensor = new(true, 0, 1, attention) },
                    Layer with { Tensor = new(true, 1, 2, attention) },
                    Layer with { Tensor = new(true, 3, 2, attention) },
                    Layer with { Tensor = new(true, 5, 1, attention) },
                    .. Sections[3..]
                ];
            }
            if (encoding != null && bundle.Layout.TensorStep(1, false) != GgmlBlock.For(encoding.Value).Elements)
                throw new InvalidDataException("A packed projection may only be cut between whole GGML blocks.");
            var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 2 };
            string task = model switch
            {
                "bart" or "t5" => "text2text-generation",
                "whisper" or "hubert" or "wavlm" or "audio-spectrogram-transformer" => "audio-classification",
                "videomae" or "vivit" or "timesformer" => "video-classification",
                "dinov2" or "dinov3_vit" => "image-feature-extraction",
                "depth_anything" => "depth-estimation",
                "vit" or "beit" => "image-classification", _ => "feature-extraction"
            };
            var job = new PipelineJob(bundle.Repository, bundle.Revision, task, total, [], [], 1, PipelineBundle.Runtime, limits);
            var chain = new PipelineParameters(job, [], new PipelinePartition(Whole));
            using var weights = new ModelWeights(new SafeTensorArchive(source.FullName), default);
            var input = new StageContext(root.CreateSubdirectory("input").FullName, source.FullName, weights,
                chain, limits, default);
            WriteInput(input, model, geometry);
            File.Copy(input.OutputPath, Path.Combine(root.FullName, "input.activation"));
            Execute(root.FullName, Whole, 1);
            string final = input.OutputPath;
            for (int i = 1; i < sections.Length - 1; ++i)
            {
                var part = sections[i].Tensor!;
                var section = new TensorSection(part.Attention, part.First, part.Count, part.Total);
                var dir = root.CreateSubdirectory($"worker-{i}");
                string path = dir.CreateSubdirectory("model").FullName;
                await hub.MaterializeAsync(bundle, new LayerRange(1, 1) { Section = section }, new(), path, default);
                var compact = new SafeTensorArchive(path);
                long payload = compact.Tensors.Sum(t => t.Length);
                if (payload >= total || payload != bundle.Layout.TensorBytes(1, section).Transfer)
                    throw new InvalidDataException("Section storage differs from its reservation.");
                File.Copy(final, Path.Combine(dir.FullName, "input.activation"));
                Execute(dir.FullName, sections, i);
                final = Path.Combine(dir.FullName, "result.bin");
            }
            var terminal = input with { Parameters = chain with { Partition = new(Whole, 2) } };
            float error = Compare(terminal, Path.Combine(root.FullName, "result.bin"), final, model);
            if (!(error <= 5e-5f)) throw new InvalidDataException($"Divergent {model} tensor sections, error {error}.");
            Console.WriteLine($"PASS {model} {image?.ToString() ?? encoding?.ToString() ?? "F32"}, {sections.Length - 2} tensor sections, max error {error:G6}.");

            void Execute(string folder, PipelineStage[] stages, int index)
            {
                var parameters = chain with { Partition = new(stages, index) };
                var reply = PipelineRunner.Run(folder, new(1, parameters));
                if (!reply.Ok || reply.Format != "igpa") throw new InvalidDataException("Missing section activation.");
            }
        }
        finally { root.Delete(true); }
    }

    private static void WriteInput(StageContext input, string model, Geometry geometry)
    {
        using var output = new ActivationStream(input, true);
        if (geometry.AxialImage is { } grid)
        {
            using var scope = NewDisposeScope();
            bool depth = model == "depth_anything";
            int count = depth ? 3 * 4 + grid.Prefix : grid.Tokens;
            var size = depth ? tensor(new[] { 3, 4, 20, 22 }) : tensor(new[] { grid.Rows, grid.Columns });
            output.Write(size, arange(count * Width, dtype: ScalarType.Float32).view(1, count, Width).cos());
            return;
        }
        bool vision = model == "vit" || geometry.PatchImage != null || geometry.PatchVideo != null;
        for (int i = 0; i < (vision ? 1 : 2); i++)
        {
            using var scope = NewDisposeScope();
            int rows = geometry.PatchVideo?.Tokens ?? (model == "audio-spectrogram-transformer" ? 8 : model == "whisper" ? 5 : 5 - i);
            var x = arange(rows * Width, dtype: ScalarType.Float32).view(1, rows, Width).cos();
            switch (model)
            {
                case "vit" or "beit" or "videomae" or "vivit" or "timesformer": output.Write(x, tensor(0)); break;
                case "audio-spectrogram-transformer": output.Write(x, tensor(5)); break;
                case "whisper": output.Write(x, zeros_like(x)); break;
                case "hubert" or "wavlm": output.Write(x, tensor(1), tensor(rows - 1), x * .25f); break;
                default: output.Write(x); break;
            }
        }
    }

    private static float Compare(StageContext stage, string full, string split, string model)
    {
        int fields = model switch
        {
            "vit" or "beit" or "videomae" or "vivit" or "timesformer" or "audio-spectrogram-transformer" or "whisper" => 2,
            "dinov2" or "dinov3_vit" or "depth_anything" => 3,
            "hubert" or "wavlm" or "labels" => 4, _ => 1
        };
        using var expected = Open(full);
        using var actual = Open(split);
        float max = 0;
        while (!expected.End)
        {
            using var scope = NewDisposeScope();
            var a = expected.Read(fields);
            var b = actual.Read(fields);
            for (int i = 0; i < fields; ++i)
            {
                if (!a[i].shape.SequenceEqual(b[i].shape) || a[i].dtype != b[i].dtype)
                    throw new InvalidDataException("Mismatched activation metadata.");
                max = Math.Max(max, (a[i] - b[i]).abs().max().to_type(ScalarType.Float32).item<float>());
            }
        }
        actual.ExpectEnd();
        return max;

        ActivationStream Open(string path)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "read"));
            var reader = stage with { Directory = directory.FullName };
            File.Copy(path, reader.InputPath);
            return new(reader, false);
        }
    }

    private static long Write(DirectoryInfo source, string model, GgmlType? encoding, AxialImageGeometry? grid, bool divided)
    {
        var list = new List<WeightSlice>();
        switch (model)
        {
            case "dinov2" or "dinov3_vit" or "depth_anything":
                string path = grid!.Stack + "0.";
                var names = grid.Projections;
                Qkv(path + "attention.", [names.Query, names.Key, names.Value], names.Output);
                Norm(path + "norm1");
                Norm(path + "norm2");
                Add(path + "layer_scale1.lambda1", Width);
                Add(path + "layer_scale2.lambda1", Width);
                if (grid.FeedForward == ImageFeedForward.Gated) Linear(path + "mlp.gate_proj", Expansion, Width);
                Linear(path + "mlp." + names.Expand, grid.FeedForward == ImageFeedForward.Packed ? 2 * Expansion : Expansion, Width);
                Linear(path + "mlp." + names.Contract, Width, Expansion);
                break;
            case "distilbert":
                const string distil = "distilbert.transformer.layer.0.";
                Qkv(distil + "attention.", ["q_lin", "k_lin", "v_lin"], "out_lin");
                Norm(distil + "sa_layer_norm");
                Norm(distil + "output_layer_norm");
                Ffn(distil + "ffn.lin1", distil + "ffn.lin2");
                break;
            case "bart":
            case "whisper":
                const string encoder = "model.encoder.layers.0.";
                Qkv(encoder + "self_attn.", ["q_proj", "k_proj", "v_proj"], "out_proj");
                Norm(encoder + "self_attn_layer_norm");
                Norm(encoder + "final_layer_norm");
                Norm("model.encoder.layer_norm");
                Ffn(encoder + "fc1", encoder + "fc2");
                if (model == "whisper") Add("layer_weights", 2);
                break;
            case "t5":
                const string t5 = "encoder.block.0.layer.";
                const string attention = t5 + "0.SelfAttention.";
                foreach (string key in new[] { "q", "k", "v" }) Add(attention + key + ".weight", 18, Width);
                Add(attention + "o.weight", Width, 18);
                Add(attention + "relative_attention_bias.weight", 32, Heads);
                Norm(t5 + "0.layer_norm", false);
                Norm(t5 + "1.layer_norm", false);
                Norm("encoder.final_layer_norm", false);
                Add(t5 + "1.DenseReluDense.wi_0.weight", Expansion, Width);
                Add(t5 + "1.DenseReluDense.wi_1.weight", Expansion, Width);
                Add(t5 + "1.DenseReluDense.wo.weight", Width, Expansion);
                break;
            case "hubert" or "wavlm":
                string audio = model + ".encoder.layers.0.";
                Qkv(audio + "attention.", ["q_proj", "k_proj", "v_proj"], "out_proj");
                if (model == "wavlm")
                {
                    Add(audio + "attention.rel_attn_embed.weight", 8, Heads);
                    Linear(audio + "attention.gru_rel_pos_linear", 8, Width / Heads);
                    Add(audio + "attention.gru_rel_pos_const", 1, Heads, 1, 1);
                }
                Norm(audio + "layer_norm");
                Norm(audio + "final_layer_norm");
                Ffn(audio + "feed_forward.intermediate_dense", audio + "feed_forward.output_dense");
                Add("layer_weights", 2);
                break;
            default:
                string root = model + ".encoder.layer.0.";
                if (model == "mpnet")
                {
                    Qkv(root + "attention.attn.", ["q", "k", "v"], "o");
                    Add("mpnet.encoder.relative_attention_bias.weight", 32, Heads);
                    Norm(root + "attention.LayerNorm");
                    Norm(root + "output.LayerNorm");
                }
                else if (model == "bert")
                {
                    BertProjections(root + "attention.", "self");
                    Add(root + "attention.self.distance_embedding.weight", 31, Width / Heads);
                    Norm(root + "attention.output.LayerNorm");
                    Norm(root + "output.LayerNorm");
                }
                else
                {
                    if (model == "vit")
                    {
                        Linear(root + "attention.attention.qkv", Width * 3, Width);
                        Linear(root + "attention.output.dense", Width, Width);
                    }
                    else BertProjections(root + "attention.", "attention");
                    if (divided)
                    {
                        Add("timesformer.embeddings.cls_token", 1, 1, Width);
                        Norm("timesformer.layernorm");
                        Norm(root + "temporal_layernorm");
                        BertProjections(root + "temporal_attention.", "attention");
                        Linear(root + "temporal_dense", Width, Width);
                    }
                    if (model == "beit")
                    {
                        const string shared = "beit.encoder.relative_position_bias.";
                        Add(shared + "relative_position_bias_table", 12, Heads);
                        list.Add(new(shared + "relative_position_index", Weights, 0, 25 * sizeof(long), "I64", [5, 5]));
                        Add(root + "attention.attention.relative_position_bias.relative_position_bias_table", 12, Heads);
                        Add(root + "attention.attention.q_bias", Width);
                        Add(root + "attention.attention.v_bias", Width);
                        Add(root + "lambda_1", Width);
                        Add(root + "lambda_2", Width);
                    }
                    Norm(root + "layernorm_before");
                    Norm(root + "layernorm_after");
                }
                Ffn(root + "intermediate.dense", root + "output.dense");
                break;
        }
        using var file = File.Create(Path.Combine(source.FullName, Weights));
        file.Write(HubClient.CompactHeader(list));
        var random = new Random(27615);
        foreach (var t in list)
        {
            if (t.DType == "I64")
            {
                var ids = Enumerable.Range(0, 25).Select(i => (long)(i * 7 % 12)).ToArray();
                file.Write(MemoryMarshal.AsBytes(ids.AsSpan()));
                continue;
            }
            if (t.Ggml is { } type)
            {
                var block = GgmlBlock.For(type);
                var bytes = new byte[t.Length];
                var expected = new float[block.Elements];
                for (int i = 0; i < bytes.Length; i += block.Bytes)
                    GgmlFixture.Pack(type, random, bytes.AsSpan(i, block.Bytes), expected);
                file.Write(bytes);
                continue;
            }
            var data = new float[t.Length / 4];
            float center = t.Dimensions.Length == 1 && t.Name.EndsWith(".weight") ? 1 : 0;
            for (int i = 0; i < data.Length; ++i) data[i] = center + .4f * (random.NextSingle() - .5f);
            file.Write(MemoryMarshal.AsBytes(data.AsSpan()));
        }
        return file.Length;

        void Add(string name, params long[] dimensions) => list.Add(new(name, Weights, 0,
            dimensions.Aggregate(4L, (n, d) => n * d), "F32", dimensions));
        void Linear(string name, int rows, int columns)
        {
            if (encoding is { } type)
            {
                var block = GgmlBlock.For(type);
                int stride = columns / block.Elements * block.Bytes;
                list.Add(new(name + ".weight", Weights, 0, rows * stride, "U8", [rows, stride]) { Ggml = type });
            }
            else Add(name + ".weight", rows, columns);
            Add(name + ".bias", rows);
        }
        void Norm(string name, bool bias = true)
        {
            Add(name + ".weight", Width);
            if (bias) Add(name + ".bias", Width);
        }
        void Qkv(string prefix, string[] fields, string output)
        {
            foreach (string key in fields) Linear(prefix + key, Width, Width);
            Linear(prefix + output, Width, Width);
        }
        void BertProjections(string prefix, string projection)
        {
            foreach (string field in new[] { "query", "key", "value" })
                Linear($"{prefix}{projection}.{field}", Width, Width);
            Linear(prefix + "output.dense", Width, Width);
        }
        void Ffn(string expand, string contract)
        {
            Linear(expand, Expansion, Width);
            Linear(contract, Width, Expansion);
        }
    }
}
