using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Finite scalar quantization, a causal decoder, and an inverse short-time Fourier transform.</summary>
public sealed record HybridCodecGeometry(HybridGeometry Decoder, int Codebooks, int CodebookSize, string Levels,
    int QuantizerWidth, int SampleRate, int Fourier, int Hop, int FrameStack)
{
    [JsonIgnore] public int FrameSamples => checked(Hop * FrameStack);
    [JsonIgnore] public int Bins => Fourier / 2 + 1;
    [JsonIgnore] public int Blocks => checked(Decoder.Layers + 2);

    public static HybridCodecGeometry Read(JsonElement config, HybridGeometry decoder)
    {
        if (config.TryGetProperty("model", out var nested)) config = nested;
        int Field(string key) => config.GetProperty(key).GetInt32();
        int width = Field("quantizer_dim"), books = Field("n_q"), n = Field("stft_n_fft");
        int rate = config.TryGetProperty("sampling_rate", out var sampleRate) ? sampleRate.GetInt32() : Field("sample_rate");
        int hop = Field("stft_hop_length"), stack = Field("stft_frame_stack");
        int[] levels = config.GetProperty("fsq_levels").EnumerateArray().Select(p => p.GetInt32()).ToArray();
        if (decoder.Axial || decoder.Width != Field("encoder_dim") || decoder.Window != Field("decoder_window") ||
            width < 1 || rate < 1 || n < 2 || n != Field("stft_win_length") || hop < 1 || hop > n ||
            (n - hop) % 2 != 0 || stack < 1 || books < 1 || levels.Length == 0 || levels.Any(x => x < 2) ||
            (long)levels.Length * books > int.MaxValue || stack > decoder.Positions)
            throw new InvalidDataException("Invalid scalar quantizer or decoder geometry.");
        int size = levels.Aggregate(1, (product, level) => checked(product * level));
        var result = new HybridCodecGeometry(decoder, books, size, CodebookDimensions.Encode(levels), width, rate, n, hop, stack);
        if (config.TryGetProperty("frame_samples", out var samples) && result.FrameSamples != samples.GetInt32())
            throw new InvalidDataException("Codec frame duration disagrees with its spectral stride.");
        return result;
    }

    public int[] Radices() => CodebookDimensions.Decode(Levels);

    public void Validate(HybridCodeGeometry depth)
    {
        if (Codebooks != depth.Codebooks || CodebookSize != depth.Eos || CodebookSize + 1L != depth.CodebookSize)
            throw new InvalidDataException("Depth codes and scalar quantizer alphabets are incompatible.");
    }

    public int BlockOf(string name, string prefix = "audio_tokenizer.")
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var suffix = name.AsSpan(prefix.Length);
        if (suffix is "quantizer.project_out.weight" or "quantizer.project_out.bias" or
            "from_quantizer.weight" or "from_quantizer.bias") return 0;
        if (suffix is "decoder.lfm.embedding_norm.weight" or "decoder.lin.weight" or "decoder.lin.bias" or
            "decoder.istft.window") return Blocks - 1;
        const string layers = "decoder.lfm.layers.";
        if (!suffix.StartsWith(layers, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var rest = suffix[layers.Length..];
        int dot = rest.IndexOf('.');
        if (dot <= 0 || !int.TryParse(rest[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            (uint)index >= (uint)Decoder.Layers) throw new InvalidDataException("Invalid neural codec layer.");
        return index + 1;
    }
}
