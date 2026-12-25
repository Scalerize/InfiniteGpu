using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public enum CodecOperation { Input, Residual, Downsample, Memory, Output }

/// <summary>One convolutional step, residual pair or recurrent layer of the waveform encoder.</summary>
public sealed record CodecLayer(string Path, CodecOperation Operation, int Input, int Width, int Kernel,
    int Stride = 1, int Dilation = 1, int Hidden = 0, int RecurrentIndex = 0);

public sealed partial record CodecEncoderGeometry(CodecLayer[] Steps, int SampleRate, int Channels, int Hop,
    int History, int Future, int Chunk, int ChunkStride, int MemoryLayers, bool Causal, bool Reflect,
    bool Normalize, bool GroupNorm, bool Snake)
{
    public const string Implementation = "waveform_codec";
    [JsonIgnore] public bool Parallel => Chunk > 0 || MemoryLayers == 0;
    [JsonIgnore] public bool Continuous => Chunk == 0 && MemoryLayers > 0;
    [JsonIgnore] public int Width => Steps[^1].Width;

    internal static PipelineNetwork Read(JsonElement root)
    {
        var shape = root.GetProperty(Implementation).Deserialize<CodecEncoderGeometry>(WindowGeometry.Options)
            ?? throw new InvalidDataException("A verified codec encoder is required.");
        int channels = shape.Steps.Max(s => Math.Max(s.Input, Math.Max(s.Width, s.Hidden)));
        return new(PipelineFamily.AudioFeatures, shape.Steps.Length - 2, channels, channels, 1, int.MaxValue,
            Hop: shape.Hop, SampleRate: shape.SampleRate) { CodecEncoder = shape };
    }

    internal int BlockOf(string name)
    {
        for (int i = 0; i < Steps.Length; ++i)
        {
            var step = Steps[i];
            if (!name.StartsWith(step.Path, StringComparison.Ordinal)) continue;
            var suffix = name.AsSpan(step.Path.Length);
            if (step.Operation == CodecOperation.Memory)
            {
                int split = suffix.LastIndexOf("_l", StringComparison.Ordinal);
                if (split <= 0 || suffix[..split] is not ("weight_ih" or "weight_hh" or "bias_ih" or "bias_hh"))
                    continue;
                var index = suffix[(split + 2)..];
                if ((index.Length == 1 || index.Length > 1 && index[0] != '0') &&
                    int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out int layer) &&
                    layer == step.RecurrentIndex) return i;
                continue;
            }
            // A downsampling layer can share its prefix with residual units. Only its
            // own kernels should travel, never a sibling projection or training state.
            if (Snake ? Periodic(step.Operation, suffix) : Convolution(step.Operation, suffix)) return i;
        }
        return PipelineNetwork.Unused;
    }

    private static bool Kernel(ReadOnlySpan<char> name) => name is "weight" or "weight_g" or "weight_v" or "bias"
        or "parametrizations.weight.original0" or "parametrizations.weight.original1";

    private static bool Periodic(CodecOperation operation, ReadOnlySpan<char> suffix)
    {
        if (operation == CodecOperation.Input) return Kernel(suffix);
        if (suffix is "snake1.alpha" || suffix is "snake2.alpha" && operation == CodecOperation.Residual) return true;
        if (suffix.StartsWith("conv1.", StringComparison.Ordinal) && operation != CodecOperation.Output ||
            suffix.StartsWith("conv2.", StringComparison.Ordinal) && operation != CodecOperation.Downsample)
            return Kernel(suffix[6..]);
        return false;
    }

    private bool Convolution(CodecOperation operation, ReadOnlySpan<char> suffix)
    {
        if (operation == CodecOperation.Residual)
        {
            if (suffix.StartsWith("block.1.", StringComparison.Ordinal) ||
                suffix.StartsWith("block.3.", StringComparison.Ordinal)) suffix = suffix[8..];
            else if (suffix.StartsWith("shortcut.", StringComparison.Ordinal)) suffix = suffix[9..];
            else return false;
        }
        return GroupNorm && suffix is ("norm.weight" or "norm.bias") ||
            suffix.StartsWith("conv.", StringComparison.Ordinal) && Kernel(suffix[5..]);
    }

    internal void ValidateProcessor(JsonElement source)
    {
        if (source.TryGetProperty("feature_size", out var channels) && channels.GetInt32() != Channels ||
            source.TryGetProperty("hop_length", out var hop) && hop.GetInt32() != Hop ||
            source.TryGetProperty("padding_side", out var side) && side.GetString() != "right" ||
            source.TryGetProperty("padding_value", out var value) && value.GetDouble() != 0 ||
            source.TryGetProperty("chunk_length_s", out var seconds) && seconds.ValueKind != JsonValueKind.Null &&
            checked((int)(seconds.GetDouble() * SampleRate)) != Chunk ||
            Chunk > 0 && source.TryGetProperty("overlap", out var overlap) && overlap.ValueKind != JsonValueKind.Null &&
            Math.Max(1, checked((int)((1d - overlap.GetDouble()) * Chunk))) != ChunkStride)
            throw new InvalidDataException("The processor does not describe the selected waveform encoder.");
    }

    public int Frames(long samples) => checked((int)((samples + Hop - 1) / Hop));

    public int Tile(int frames)
    {
        if (frames < 1) throw new ArgumentOutOfRangeException(nameof(frames));
        // A causal final convolution reflects the first few rows of the complete sequence.
        return Continuous ? Math.Max(Steps[^1].Kernel, frames) : frames;
    }

    public bool Carry(int block) => Steps[block] is { Operation: CodecOperation.Memory } memory &&
        memory.RecurrentIndex + 1 < MemoryLayers;
}

public sealed partial record PipelineNetwork
{
    public CodecEncoderGeometry? CodecEncoder { get; init; }
}
