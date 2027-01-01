using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    private static readonly JsonSerializerOptions ConfigJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, AllowDuplicateProperties = false
    };
    private sealed record GenerationSettings(JsonElement? EosTokenId);
    public AbsoluteProjection? Absolute { get; init; }
    public CrossAttentionGeometry? CrossAttention { get; init; }
    public DecoderStorage? Storage { get; init; }
    public DeltaGeometry? Delta { get; init; }
    public ResidualNormalization? Residuals { get; init; }
    public DecoderTower? Tower { get; init; }
    public RotaryAxes? Axes { get; init; }
    public required string ModelType { get; init; }
    public required int NumHiddenLayers { get; init; }
    public required int HiddenSize { get; init; }
    public required int IntermediateSize { get; init; }
    public required int NumAttentionHeads { get; init; }
    [JsonIgnore] public int StateWidth => checked(HiddenSize * (Delta?.Streams?.Count ?? 1));
    public int? HeadDim { get; init; }
    public int? NumKeyValueHeads { get; init; }
    public required int MaxPositionEmbeddings { get; init; }
    public required int VocabSize { get; init; }
    public string? TorchDtype { get; init; }
    public string? Dtype { get; init; }
    [JsonIgnore] public int SourceWeightBytes => (Dtype ?? TorchDtype) is "float16" or "bfloat16" ? 2 : 4;
    public bool TieWordEmbeddings { get; init; }
    public bool AttentionBias { get; init; }
    public bool MlpBias { get; init; }
    public bool RopeInterleaved { get; init; }
    public bool UseSlidingWindow { get; init; }
    public int? SlidingWindow { get; init; }
    public int? MaxWindowLayers { get; init; }
    public string[]? LayerTypes { get; init; }
    public double RopeTheta { get; init; } = 10000;
    public JsonElement? RopeParameters { get; init; }
    public JsonElement? RopeScaling { get; init; }
    public double RmsNormEps { get; init; } = 1e-6;
    public string HiddenAct { get; init; } = "silu";
    public JsonElement? EosTokenId { get; init; }
    [JsonIgnore]
    public TransformerShape Shape => new(NumHiddenLayers, HiddenSize, IntermediateSize, NumAttentionHeads,
        NumKeyValueHeads ?? NumAttentionHeads, HeadDim ?? HiddenSize / NumAttentionHeads, VocabSize,
        MaxPositionEmbeddings, TieWordEmbeddings, AttentionBias || ModelType == "qwen2",
        RopeParameters is { } rope && rope.TryGetProperty("rope_theta", out var theta) ? theta.GetDouble() : RopeTheta,
        RmsNormEps, ModelType == "qwen3" || Residuals?.QueryKeyNorm == true || Delta != null || Hybrid != null || Experts?.QueryKeyNorm == true,
        Hybrid?.Geometry.Window ?? WindowSize(),
        Pattern(), Scaling(),
        Experts?.OutputBias ?? (AttentionBias && (Latent != null || ModelType is "llama" or "qwen3" or "gpt2")),
        MlpBias, UseSlidingWindow ? MaxWindowLayers ?? 0 : 0, Absolute)
        { Gated = ProjectionStorage, Storage = Storage, Delta = Delta, Latent = Latent, StateSpace = StateSpace, Hybrid = Hybrid, Experts = Experts, Residuals = Residuals, Tower = Tower, Axes = Axes,
            PartialRotation = RotationWidth(), CrossAttention = CrossAttention };

    public static bool Supports(string modelType) =>
        modelType is "llama" or "qwen2" or "qwen3" or "mistral" or "gpt2" or ExpertGeometry.Implementation or
            LatentAttentionGeometry.Implementation or ResidualNormalization.Implementation;

    private int WindowSize() => ModelType == "mistral" && SlidingWindow != null || UseSlidingWindow || LayerTypes?.Contains("sliding_attention") == true
        ? SlidingWindow ?? throw new InvalidDataException("Sliding attention requires a window.") : 0;

    private string? Pattern()
    {
        if (LayerTypes != null)
            return new string(LayerTypes.Select(type => type switch
            {
                "full_attention" => 'f', "sliding_attention" => 's',
                _ => throw new NotSupportedException("Unsupported attention layer type.")
            }).ToArray());
        return null;
    }

    public static DecoderConfig Read(string directory, int maxMetadataBytes = int.MaxValue, SafeTensorArchive? archive = null)
    {
        var path = Path.Combine(directory, "config.json");
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < 2 || file.Length > maxMetadataBytes) throw new InvalidDataException("Missing or oversized config.json.");
        var json = File.ReadAllBytes(path);
        using var description = JsonDocument.Parse(json);
        DecoderConfig? bound = null;
        if (!description.RootElement.TryGetProperty("num_hidden_layers", out _) ||
            !description.RootElement.TryGetProperty("hidden_size", out _) ||
            !description.RootElement.TryGetProperty("model_type", out var type) || !Supports(type.GetString()!) ||
            description.RootElement.TryGetProperty("num_experts_per_tok", out _) ||
            description.RootElement.TryGetProperty("kv_lora_rank", out _) ||
            description.RootElement.TryGetProperty("quantization", out _) ||
            description.RootElement.TryGetProperty("quantization_config", out _) ||
            archive?.Tensors.Any(GroupedCheckpoint.IsPacked) == true)
        {
            archive ??= new SafeTensorArchive(directory, maxMetadataBytes);
            if (!GroupedCheckpoint.HasPacked(description.RootElement, archive.Tensors))
                bound = TryFromHybrid(description.RootElement, archive.Tensors);
            if (bound == null)
            {
                var binding = TensorSchema.Bind(description.RootElement, archive.Tensors);
                bound = binding.Decoder;
                if (binding.Network.Gated != null) bound = FromGated(binding.Network.Gated.TextConfig, archive.Tensors);
                json = binding.ResolvedConfig ?? json;
                if (binding.Network.SpeechEncoder is { Decoder: true } ||
                    binding.Network.Family == PipelineFamily.Sequence && binding.Program.Tasks.Contains("text2text-generation"))
                    bound = FromCrossAttention(JsonSerializer.Deserialize<JsonElement>(json), binding.Network, archive.Tensors);
            }
        }
        var config = bound ?? Parse(json);
        if (bound == null && archive != null) config = config.BindWeights(archive.Tensors);
        var generation = new FileInfo(Path.Combine(directory, "generation_config.json"));
        if (!generation.Exists) return config;
        if (generation.Length < 2 || generation.Length > maxMetadataBytes)
            throw new InvalidDataException("Invalid generation configuration size.");
        return config.WithGenerationSettings(File.ReadAllBytes(generation.FullName));
    }

    public static DecoderConfig Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length < 2) throw new InvalidDataException("Invalid decoder config size.");
        var config = JsonSerializer.Deserialize<DecoderConfig>(json, ConfigJson)
            ?? throw new InvalidDataException("Empty decoder config.");
        config.Validate();
        return config;
    }

    public void Validate()
    {
        if ((ModelType == LatentAttentionGeometry.Implementation) != (Latent != null && Experts == null) ||
            Latent != null && (Storage == null || Tower == null || HiddenAct != "silu" || MlpBias ||
                LayerTypes != null || RopeInterleaved || Shape.OutputBias != AttentionBias))
            throw new InvalidDataException(TensorProgram.Incomplete);
        if (StateSpace != null || ModelType == SelectiveStateGeometry.Implementation)
        {
            ValidateStateSpace();
            return;
        }
        if ((ModelType == CrossAttentionGeometry.Implementation) != (CrossAttention != null) ||
            (CrossAttention != null) != (Generation != null))
            throw new InvalidDataException(TensorProgram.Incomplete);
        if (CrossAttention != null)
        {
            ValidateConditional();
            return;
        }
        if (StoredRotaryAmplitude != null && Storage is not { IsGguf: true })
            throw new InvalidDataException("Stored rotary factors require GGUF storage.");
        if ((ModelType == ResidualNormalization.Implementation) != (Residuals != null) ||
            Residuals != null && Residuals.Activation != HiddenAct)
            throw new InvalidDataException(TensorProgram.Incomplete);
        if ((ModelType == ExpertGeometry.Implementation) != (Experts != null) ||
            Experts != null && (Storage == null || Experts.Activation != HiddenAct))
            throw new InvalidDataException("A sparse decoder needs validated routing and storage metadata.");
        if (Hybrid != null)
        {
            ValidateHybrid();
            return;
        }
        if (Delta != null && (Storage == null || Delta.RawParameters == Storage.IsGguf) ||
            Storage != null && (Storage.IsGguf && Absolute != null || Gated != null || ProjectionStorage != null))
            throw new InvalidDataException(TensorProgram.Incomplete);
        if (Gated != null || ProjectionStorage != null)
        {
            ValidateGated();
            return;
        }
        if (!Supports(ModelType) || (ModelType == "gpt2") != (Absolute != null) ||
            Absolute == null && Experts == null && Residuals == null && HiddenAct != "silu" || RopeInterleaved ||
            RopeParameters is { ValueKind: not JsonValueKind.Object })
            throw new NotSupportedException("Unsupported attention or feed-forward operations in this decoder.");
        if (NumAttentionHeads <= 0 || (HeadDim is null && HiddenSize % NumAttentionHeads != 0))
            throw new InvalidDataException("Invalid decoder head width.");
        var shape = Shape;
        shape.Validate();
        Storage?.Validate(shape);
        CollectEndTokens(EosTokenId, null);
    }

    // Some instruct checkpoints put the turn terminator in config.json and the full set of
    // terminal IDs in generation_config.json. Never import sampling or length defaults.
    internal DecoderConfig WithGenerationSettings(ReadOnlySpan<byte> json)
    {
        if (json.Length < 2)
            throw new InvalidDataException("Invalid generation configuration size.");
        if (CrossAttention != null) return WithCrossGeneration(json);
        var settings = JsonSerializer.Deserialize<GenerationSettings>(json, ConfigJson)
            ?? throw new InvalidDataException("Missing generation settings.");
        if (settings.EosTokenId == null) return this;
        var ids = new HashSet<int>();
        CollectEndTokens(EosTokenId, ids);
        CollectEndTokens(settings.EosTokenId, ids);
        return this with { EosTokenId = JsonSerializer.SerializeToElement(ids.Order()) };
    }

    // Some grid checkpoints declare document EOS in text_config and the distinct
    // chat terminator only in the tokenizer of the same immutable revision.
    internal DecoderConfig WithChatTerminator(JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("eos_token", out var eos) || eos.ValueKind != JsonValueKind.String ||
            !eos.ValueEquals("<|im_end|>") ||
            !metadata.TryGetProperty("added_tokens_decoder", out var map) || map.ValueKind != JsonValueKind.Object)
            return this;

        int? terminal = null;
        foreach (var token in map.EnumerateObject())
        {
            if (token.Value.ValueKind != JsonValueKind.Object ||
                !token.Value.TryGetProperty("special", out var special) || special.ValueKind != JsonValueKind.True ||
                !token.Value.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String ||
                !content.ValueEquals("<|im_end|>")) continue;
            if (terminal.HasValue || !int.TryParse(token.Name, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int id) || (uint)id >= (uint)VocabSize)
                throw new InvalidDataException("Invalid or ambiguous chat EOS token.");
            terminal = id;
        }
        if (terminal is not int end || IsEnd(end)) return this;
        var ids = new HashSet<int> { end };
        CollectEndTokens(EosTokenId, ids);
        return this with { EosTokenId = JsonSerializer.SerializeToElement(ids.Order()) };
    }

    private void CollectEndTokens(JsonElement? configured, HashSet<int>? destination)
    {
        if (configured is not { } eos) return;
        if (eos.ValueKind == JsonValueKind.Number) Add(eos);
        else if (eos.ValueKind == JsonValueKind.Array && eos.GetArrayLength() > 0)
        {
            foreach (var token in eos.EnumerateArray()) Add(token);
        }
        else throw new InvalidDataException("Invalid EOS token list.");

        void Add(JsonElement token)
        {
            if (token.ValueKind != JsonValueKind.Number || !token.TryGetInt32(out int id) || (uint)id >= (uint)VocabSize)
                throw new InvalidDataException("EOS token outside the model vocabulary.");
            destination?.Add(id);
        }
    }

    public bool IsEnd(int tokenId)
    {
        if (EosTokenId is not { } eos) return false;
        if (eos.ValueKind == JsonValueKind.Number) return eos.GetInt32() == tokenId;
        foreach (var end in eos.EnumerateArray())
            if (end.GetInt32() == tokenId) return true;
        return false;
    }
}
