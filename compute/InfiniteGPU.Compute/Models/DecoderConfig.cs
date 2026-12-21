using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed record DecoderConfig
{
    private static readonly JsonSerializerOptions ConfigJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, AllowDuplicateProperties = false
    };
    internal const int GenerationBytes = 65536;
    private const int MaxEndTokens = 32;
    private sealed record GenerationSettings(JsonElement? EosTokenId);
    public required string ModelType { get; init; }
    public required int NumHiddenLayers { get; init; }
    public required int HiddenSize { get; init; }
    public required int IntermediateSize { get; init; }
    public required int NumAttentionHeads { get; init; }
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
    public double RopeTheta { get; init; } = 10000;
    public JsonElement? RopeScaling { get; init; }
    public double RmsNormEps { get; init; } = 1e-6;
    public string HiddenAct { get; init; } = "silu";
    public JsonElement? EosTokenId { get; init; }
    [JsonIgnore]
    public TransformerShape Shape => new(NumHiddenLayers, HiddenSize, IntermediateSize, NumAttentionHeads,
        NumKeyValueHeads ?? NumAttentionHeads, HeadDim ?? HiddenSize / NumAttentionHeads, VocabSize,
        MaxPositionEmbeddings, TieWordEmbeddings, AttentionBias || ModelType == "qwen2", RopeTheta, RmsNormEps);

    public static DecoderConfig Read(string directory)
    {
        var path = Path.Combine(directory, "config.json");
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is < 2 or > 1048576) throw new InvalidDataException("Missing or oversized config.json.");
        using var stream = file.OpenRead();
        var config = JsonSerializer.Deserialize<DecoderConfig>(stream, ConfigJson)
            ?? throw new InvalidDataException("Empty model configuration.");
        config.Validate();
        var generation = new FileInfo(Path.Combine(directory, "generation_config.json"));
        if (!generation.Exists) return config;
        if (generation.Length is < 2 or > GenerationBytes)
            throw new InvalidDataException("Invalid generation configuration size.");
        return config.WithGenerationSettings(File.ReadAllBytes(generation.FullName));
    }

    public static DecoderConfig Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length is < 2 or > 1048576) throw new InvalidDataException("Invalid decoder config size.");
        var config = JsonSerializer.Deserialize<DecoderConfig>(json, ConfigJson)
            ?? throw new InvalidDataException("Empty decoder config.");
        config.Validate();
        return config;
    }

    public void Validate()
    {
        if (ModelType is not ("llama" or "qwen2") || HiddenAct != "silu" || MlpBias || RopeInterleaved ||
            UseSlidingWindow || (ModelType == "llama" && AttentionBias) || RopeScaling is not null)
            throw new NotSupportedException("Expected a dense Llama or Qwen2 decoder with standard RoPE, RMSNorm and SwiGLU.");
        if (NumAttentionHeads <= 0 || (HeadDim is null && HiddenSize % NumAttentionHeads != 0))
            throw new InvalidDataException("Invalid decoder head width.");
        Shape.Validate();
        CollectEndTokens(EosTokenId, null);
    }

    // Some instruct checkpoints put the turn terminator in config.json and the full set of
    // terminal IDs in generation_config.json. Never import sampling or length defaults.
    internal DecoderConfig WithGenerationSettings(ReadOnlySpan<byte> json)
    {
        if (json.Length is < 2 or > GenerationBytes)
            throw new InvalidDataException("Invalid generation configuration size.");
        var settings = JsonSerializer.Deserialize<GenerationSettings>(json, ConfigJson)
            ?? throw new InvalidDataException("Missing generation settings.");
        if (settings.EosTokenId == null) return this;
        var ids = new HashSet<int>();
        CollectEndTokens(EosTokenId, ids);
        CollectEndTokens(settings.EosTokenId, ids);
        if (ids.Count > MaxEndTokens) throw new InvalidDataException("Too many termination tokens.");
        return this with { EosTokenId = JsonSerializer.SerializeToElement(ids.Order()) };
    }

    private void CollectEndTokens(JsonElement? configured, HashSet<int>? destination)
    {
        if (configured is not { } eos) return;
        if (eos.ValueKind == JsonValueKind.Number) Add(eos);
        else if (eos.ValueKind == JsonValueKind.Array && eos.GetArrayLength() is > 0 and <= MaxEndTokens)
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
