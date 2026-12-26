using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

/// <summary>One complete recurrent/recurrent/recurrent/indexed group of the Qwen4
/// checkpoint, including its private lexical lookup and separate vision branch.</summary>
internal static class DeltaPhaseFixture
{
    private const int Layers = 4, Hidden = 128, Vocabulary = 2048, End = 2000, Heads = 8, Width = 32;
    private const int Experts = 256, Selected = 8, Channels = 32, Rank = 16, Streams = 4;
    private const int Rows = 32768, Parts = 8, Vision = 16;
    private const string Prefix = "model.language_model.";
    private const string Weights = "model.safetensors";
    private static readonly PerLayerEmbedding Lexical = new([1], 3, 8, Hidden, 4, Rows, Parts, End);

    internal static void Write(DirectoryInfo directory)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model_type = "qwen4_moe", image_token_id = End + 1, video_token_id = End + 2,
            vision_start_token_id = End + 3, vision_end_token_id = End + 4,
            text_config = new
            {
                model_type = "qwen4_moe_text", dtype = "bfloat16", num_hidden_layers = Layers, hidden_size = Hidden,
                vocab_size = Vocabulary, eos_token_id = End, tie_word_embeddings = false, max_position_embeddings = 128,
                num_attention_heads = Heads, num_key_value_heads = 1, head_dim = Width, rms_norm_eps = 1e-6,
                hidden_act = "silu", output_gate_type = "sigmoid", full_attention_interval = Layers,
                layer_types = new[] { "linear_attention", "linear_attention", "linear_attention", "full_attention" },
                linear_conv_kernel_dim = 4, linear_num_key_heads = Heads, linear_num_value_heads = Heads * 2,
                linear_key_head_dim = Width / 2, linear_value_head_dim = Width / 2,
                hc_count = Streams, hc_lowrank = Rank, num_experts = Experts, num_experts_per_tok = Selected,
                moe_intermediate_size = Channels, shared_expert_intermediate_size = Channels,
                indexer_n_heads = 4, indexer_kv_heads = 1, indexer_head_dim = Width / 2,
                indexer_budget = 4, indexer_compress_ratio = 2,
                ngram_size = Lexical.Order, heads_per_ngram = Lexical.HeadsPerOrder, ple_layer_ids = new[] { 2 },
                ple_embed_dim = Lexical.Width, ple_conv_kernel_size = Lexical.Kernel, split_ngram_parts = Parts,
                rope_parameters = new
                {
                    partial_rotary_factor = .25, rope_theta = 10000000, rope_type = "default",
                    mrope_interleaved = true, mrope_section = new[] { 2, 1, 1 }
                }
            },
            vision_config = new
            {
                model_type = "qwen4_moe_vision", depth = 1, hidden_size = Vision, num_heads = 2, in_channels = 3,
                intermediate_size = Vision * 2, patch_size = 4, temporal_patch_size = 2, spatial_merge_size = 2,
                out_hidden_size = Hidden, num_position_embeddings = 16, hidden_act = "gelu_pytorch_tanh"
            }
        });
        File.WriteAllBytes(Path.Combine(directory.FullName, "config.json"), metadata);
        File.WriteAllText(Path.Combine(directory.FullName, "preprocessor_config.json"),
            """{"patch_size":4,"temporal_patch_size":2,"merge_size":2}""");
        var tokenizer = directory.CreateSubdirectory("tokenizer-compat");
        var vocabulary = Enumerable.Range(0, Vocabulary).Select(i => i switch
        {
            0 => "[UNK]", 1 => "1", 2 => "+", 3 => "=", 4 => "2", End => "[END]", _ => $"token{i}"
        }).Select((text, index) => (text, index)).ToDictionary(x => x.text, x => x.index);
        File.WriteAllBytes(Path.Combine(tokenizer.FullName, "tokenizer.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "1.0", pre_tokenizer = new { type = "Whitespace" },
            model = new { type = "WordLevel", unk_token = "[UNK]", vocab = vocabulary }
        }));

        var shape = new DecoderConfig
        {
            ModelType = ExpertGeometry.Implementation, NumHiddenLayers = Layers, HiddenSize = Hidden,
            IntermediateSize = Channels, NumAttentionHeads = Heads, NumKeyValueHeads = 1, HeadDim = Width,
            MaxPositionEmbeddings = 128, VocabSize = Vocabulary,
            Delta = new("rrri", Heads, Heads * 2, Width / 2, 4, Width / 4, false, false)
            {
                RawParameters = true, SigmoidGate = true, Prefix = Prefix, Index = new(4, Width / 2, 2, 4),
                Streams = new(Streams, Rank, Lexical)
            },
            Experts = new(Experts, Selected, Channels, Channels, new string('e', Layers),
                ExpertPacking.FusedGateUp, true, "silu", WeightSuffix: false, QueryKeyNorm: true)
        }.Shape;
        var description = WeightLayout.Enumerate(shape, new(0, Layers), false).Concat(Visual());
        var slices = description.Select(t => new WeightSlice(t.Name, Weights, 0,
            t.StorageBytes(2), t.StorageType ?? "BF16", t.Dimensions)).ToArray();
        using var output = File.Create(Path.Combine(directory.FullName, Weights));
        output.Write(HubClient.CompactHeader(slices));
        var random = new Random(7921);
        foreach (var t in slices)
        {
            if (t.DType == "I64")
            {
                var ids = new long[t.Length / sizeof(long)];
                int rows = Lexical.Rows / Lexical.Heads;
                for (int i = 0; i < ids.Length; i++)
                    ids[i] = t.Name.EndsWith("layer_multipliers", StringComparison.Ordinal) ? 2 * i + 1 :
                        t.Name.EndsWith("ngram_heads_offsets", StringComparison.Ordinal) ? i * rows : rows;
                output.Write(MemoryMarshal.AsBytes(ids.AsSpan()));
                continue;
            }
            var data = new ushort[t.Length / sizeof(ushort)];
            bool norm = t.Name.EndsWith("norm.weight", StringComparison.Ordinal) && t.Dimensions.Length == 1;
            for (int i = 0; i < data.Length; ++i)
            {
                float value = (norm ? 1f : 0f) + .16f * (random.NextSingle() - .5f);
                data[i] = (ushort)(BitConverter.SingleToUInt32Bits(value) >> 16);
            }
            output.Write(MemoryMarshal.AsBytes(data.AsSpan()));
        }
    }

    private static IEnumerable<TensorShape> Visual()
    {
        const string root = "model.visual.", path = root + "blocks.0.";
        yield return new(root + "patch_embed.proj.weight", [Vision, 3, 2, 4, 4]);
        yield return new(root + "patch_embed.proj.bias", [Vision]);
        yield return new(root + "pos_embed.weight", [16, Vision]);
        foreach (var prefix in new[] { path + "norm1", path + "norm2", root + "merger.norm" })
        {
            yield return new(prefix + ".weight", [Vision]);
            yield return new(prefix + ".bias", [Vision]);
        }
        foreach (var (name, rows, columns) in new[]
        {
            (path + "attn.qkv", 3 * Vision, Vision), (path + "attn.proj", Vision, Vision),
            (path + "mlp.linear_fc1", Vision * 2, Vision), (path + "mlp.linear_fc2", Vision, Vision * 2),
            (root + "merger.linear_fc1", Vision * 4, Vision * 4), (root + "merger.linear_fc2", Hidden, Vision * 4)
        })
        {
            yield return new(name + ".weight", [rows, columns]);
            yield return new(name + ".bias", [rows]);
        }
    }
}
