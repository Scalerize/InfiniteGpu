using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Bind the GGUF operation vocabulary to the same projections used for safetensors.
/// No filename, repository, class from the Hub or quantization label participates in model selection.</summary>
public static partial class GgufDecoder
{
    public static DecoderConfig Bind(GgufHeader header) => Bind(header, header.Tensors);

    internal static DecoderConfig Bind(GgufHeader header, IReadOnlyList<GgufTensor> tensors)
    {
        string prefix = header.Architecture + ".";
        int Int(string name, int? fallback = null) => header.Number(prefix + name, fallback);
        var directory = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        int layers = Int("block_count");
        int width = Int("embedding_length");
        int heads = Int("attention.head_count");
        if (layers <= 0 || layers > directory.Count || heads <= 0 || width < 2) throw GgufHeader.Invalid();
        int dim = Int("attention.key_length", width / heads);
        int rotation = Int("rope.dimension_count", dim);
        bool hasRates = directory.ContainsKey("blk.0.ssm_dt.bias") || header.Fields.ContainsKey(prefix + "ssm.state_size");
        if (dim <= 0 || Int("attention.value_length", dim) != dim ||
            rotation <= 0 || rotation > dim || (rotation & 1) != 0 || Int("vocab_size", header.Vocabulary) != header.Vocabulary)
            throw new NotSupportedException(TensorProgram.Incomplete);
        if (!hasRates) ExpandJoined(directory, checked(heads * dim), Int("feed_forward_length", 0));
        bool qkNorm = directory.Keys.Any(k => k.EndsWith(".attn_q_norm.weight", StringComparison.Ordinal));
        bool bias = directory.ContainsKey("blk.0.attn_q.bias");
        bool outputBias = directory.ContainsKey("blk.0.attn_output.bias");
        var experts = Experts(header, directory, layers, qkNorm, outputBias);
        // The GGUF architecture tag specifies the stored order of each pair of rotary channels.
        bool adjacent = header.Architecture switch
        {
            "llama" or "mistral" => true,
            "qwen2" or "qwen3" or "qwen35" or "gemma2" or "gemma3" or "phi3" => false,
            "qwen2moe" or "qwen3moe" when experts != null => false,
            "qwen35moe" or "qwen3next" when experts != null && hasRates => false,
            _ => throw new NotSupportedException($"Unsupported GGUF operations for {header.Architecture}.")
        };
        DeltaGeometry? delta = null;
        if (hasRates)
        {
            var pattern = new char[layers];
            for (int i = 0; i < layers; ++i)
                pattern[i] = directory.ContainsKey($"blk.{i}.ssm_dt.bias") ? 'r' : 'a';
            int recurrent = Array.IndexOf(pattern, 'r');
            if (recurrent < 0 || !qkNorm) throw GgufHeader.Invalid();
            bool grouped = directory.ContainsKey($"blk.{recurrent}.ssm_ba.weight");
            delta = new(new string(pattern), Int("ssm.group_count"), Int("ssm.time_step_rank"),
                Int("ssm.state_size"), Int("ssm.conv_kernel"), rotation,
                directory.ContainsKey($"blk.{recurrent}." + (grouped ? "ssm_in.weight" : "attn_qkv_gate.weight")),
                grouped || directory.ContainsKey($"blk.{recurrent}.ssm_beta_alpha.weight"))
                { GroupedProjections = grouped };
            if (Int("ssm.inner_size", delta.ValueWidth) != delta.ValueWidth) throw GgufHeader.Invalid();
        }
        var residuals = ReadResiduals(header, layers, width, heads, dim, qkNorm);
        int window = Int("attention.sliding_window", header.Architecture == "gemma2" ? 4096 : 0);
        bool stored = directory.ContainsKey(RotaryWeights.Short) || directory.ContainsKey(RotaryWeights.Long);
        int context = Int("context_length");
        int original = stored ? Int("rope.scaling.original_context_length") : 0;
        int eos = header.Number("tokenizer.ggml.eos_token_id", -1);
        var config = new DecoderConfig
        {
            ModelType = residuals != null ? ResidualNormalization.Implementation
                : experts != null ? ExpertGeometry.Implementation : qkNorm ? "qwen3" : bias ? "qwen2" : "llama",
            Residuals = residuals,
            HiddenAct = residuals?.Activation ?? "silu",
            Experts = experts,
            NumHiddenLayers = layers,
            HiddenSize = width,
            IntermediateSize = Int("feed_forward_length", experts?.Channels),
            NumAttentionHeads = heads,
            NumKeyValueHeads = Int("attention.head_count_kv", heads),
            HeadDim = dim,
            PartialRotaryFactor = hasRates ? 1 : (double)rotation / dim,
            MaxPositionEmbeddings = context,
            OriginalMaxPositionEmbeddings = stored ? original : null,
            StoredRotaryAmplitude = stored ? header.Real(prefix + "rope.scaling.attn_factor",
                RotaryScaling.Amplitude(context, original)) : null,
            VocabSize = header.Vocabulary,
            TieWordEmbeddings = !directory.ContainsKey("output.weight"),
            AttentionBias = bias && (experts != null || outputBias),
            MlpBias = directory.ContainsKey("blk.0.ffn_gate.bias"),
            RopeTheta = header.Real(prefix + "rope.freq_base", 10000),
            RopeScaling = stored && header.Text(prefix + "rope.scaling.type") == "longrope" ? null : Scaling(header),
            LayerTypes = Windows(header, layers, window),
            RmsNormEps = header.Real(prefix + "attention.layer_norm_rms_epsilon", 1e-6),
            UseSlidingWindow = window > 0, SlidingWindow = window,
            EosTokenId = eos < 0 ? null : JsonSerializer.SerializeToElement(eos),
            Delta = delta
        };
        var shape = config.Shape;
        shape.Validate();
        var codes = new byte[directory.Count];
        int n = 0;
        foreach (var logical in WeightLayout.Enumerate(shape, new(0, layers), false))
        {
            var tensor = Require(directory, logical, shape);
            codes[n++] = checked((byte)tensor.Type);
        }
        if (n != codes.Length) throw new NotSupportedException("Unmapped tensors in GGUF checkpoint.");
        config = config with { Storage = new(codes, adjacent) };
        config.Validate();
        return config;
    }

    private static GgufTensor Require(Dictionary<string, GgufTensor> directory, TensorShape tensor, TransformerShape shape)
    {
        string name = Name(tensor.Name, shape.Delta != null, shape.Delta?.GroupedProjections == true, shape.Residuals != null);
        // A shared gate is a dot product. GGUF can omit its singleton output axis.
        if (!directory.Remove(name, out var item) || RotaryWeights.Includes(name) && item.Type != GgmlType.F32 ||
            !item.Dimensions.AsSpan().SequenceEqual(tensor.Dimensions) &&
            !(name.EndsWith(".ffn_gate_inp_shexp.weight", StringComparison.Ordinal) &&
              item.Dimensions is [var width] && tensor.Dimensions is [1, var expected] && expected == width))
            throw new InvalidDataException($"Missing or incompatible GGUF tensor {name}.");
        return item;
    }

    internal static IReadOnlyCollection<WeightSlice> Index(IReadOnlyList<GgufTensor> directory, string file,
        DecoderConfig config, IReadOnlySet<string>? selected = null)
    {
        var shape = config.Shape;
        var storage = shape.Storage ?? throw GgufHeader.Invalid();
        var entries = new Dictionary<string, GgufTensor>(directory.Count, StringComparer.Ordinal);
        foreach (var t in directory)
            if (!entries.TryAdd(t.Name, t)) throw GgufHeader.Invalid();
        if (shape.Delta == null) ExpandJoined(entries, shape.QueryWidth, shape.Expansion);
        if (selected == null && entries.Count != storage.Encodings.Length) throw GgufHeader.Invalid();
        var result = new WeightSlice[selected?.Count ?? entries.Count];
        var full = new LayerRange(0, shape.Layers);
        int i = 0, index = 0;
        using var physical = WeightLayout.ForStage(shape, full, false).GetEnumerator();
        foreach (var logical in WeightLayout.Enumerate(shape, full, false))
        {
            if (!physical.MoveNext() || index >= storage.Encodings.Length) throw GgufHeader.Invalid();
            var encoding = (GgmlType)storage.Encodings[index++];
            if (selected != null && !selected.Contains(logical.Name)) continue;
            var item = Require(entries, logical, shape);
            if (item.Type != encoding) throw GgufHeader.Invalid();
            var target = physical.Current;
            var slice = new WeightSlice(target.Name, item.Volume ?? file, item.Offset, item.Length, target.StorageType!, target.Dimensions);
            slice.Validate(target);
            result[i++] = slice;
        }
        if (i != result.Length || index != storage.Encodings.Length || physical.MoveNext()) throw GgufHeader.Invalid();
        return result;
    }
}
