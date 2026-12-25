using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One convolutional spectrogram encoder, with optional text generation and classification heads.</summary>
public sealed record SpeechEncoderGeometry(string Prefix, bool Decoder, bool Classifier, bool Weighted, int Bands,
    long DecoderElements, long ClassifierElements)
{
    internal const string Property = "speech_encoder";
    public const int DefaultHop = 160;
    public const int DefaultFft = 400;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [JsonIgnore] internal string? Task { get; init; }
    [JsonIgnore] internal int Hop { get; init; } = DefaultHop;
    [JsonIgnore] internal int Fft { get; init; } = DefaultFft;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Languages { get; init; }
    public int Vocabulary { get; init; }
    internal bool UsesDecoder => Decoder && Task is null or "automatic-speech-recognition";
    private bool UsesClassifier => Classifier && Task is null or "audio-classification";

    internal JsonNode? Write() => JsonSerializer.SerializeToNode(this, Options);
    internal static SpeechEncoderGeometry? Read(JsonElement config) =>
        config.TryGetProperty(Property, out var item) ? item.Deserialize<SpeechEncoderGeometry>(Options) : null;

    internal SpeechEncoderGeometry WithProcessor(JsonElement processor, int positions)
    {
        int Read(string name, int fallback)
        {
            if (!processor.TryGetProperty(name, out var element)) return fallback;
            if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int n) || n < 1)
                throw new InvalidDataException("Invalid audio preprocessing.");
            return n;
        }
        int hop = Read("hop_length", DefaultHop), fft = Read("n_fft", DefaultFft);
        if (Read("feature_size", Bands) != Bands || fft < 2 || fft / 2 >= 2L * positions * hop ||
            2L * positions * hop > int.MaxValue) throw new InvalidDataException("Incompatible spectrogram settings.");
        return this with { Hop = hop, Fft = fft };
    }

    internal int? OutputBlock(string name, int last)
    {
        if (name == "layer_weights") return UsesClassifier && Weighted ? PipelineNetwork.Shared : PipelineNetwork.Unused;
        if (name.StartsWith("classifier.", StringComparison.Ordinal) || name.StartsWith("projector.", StringComparison.Ordinal))
            return UsesClassifier ? last : PipelineNetwork.Unused;
        if (name.StartsWith(Prefix + "encoder.layer_norm.", StringComparison.Ordinal)) return last - 1;
        if (name.StartsWith(Prefix + "encoder.", StringComparison.Ordinal)) return null;
        return UsesDecoder ? last : PipelineNetwork.Unused;
    }

    public long[] Workspace(PipelineNetwork model, long binaryBytes, int tile = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tile);
        checked
        {
            long n = model.Positions;
            long rows = n * model.Width * sizeof(float);
            long mix = UsesClassifier && Weighted ? 2 * rows : 0;
            long transformer = mix + PatchImageGeometry.LayerWorkspace(n, model.Width, model.Heads,
                model.Expansion, tile, relativeBias: false);
            long frames = 2 * n, frequencies = Fft / 2L + 1;
            long spectrum = (frames * (3L * Hop + 4L * Bands + 5 * frequencies) + Bands * frequencies) * sizeof(float);
            // Only the middle blocks build attention tiles. The stem uses a sliding
            // three-sample kernel, while the output runs one decoder query at a time.
            long convolution = (4 * frames * Bands + 12 * n * model.Width) * sizeof(float);
            long output = Math.Max(UsesDecoder ? DecoderElements : 0, UsesClassifier ? ClassifierElements : 0);
            var workspace = new long[model.Blocks];
            Array.Fill(workspace, transformer + binaryBytes);
            workspace[0] = Math.Max(spectrum, convolution) + mix + binaryBytes;
            workspace[^1] = 6 * rows + mix + output * sizeof(float) + binaryBytes;
            return workspace;
        }
    }
}
