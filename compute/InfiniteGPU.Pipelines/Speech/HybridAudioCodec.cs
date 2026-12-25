using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Separate entry, causal layer ranges and spectral projection so each stage can load only its own weights.</summary>
internal sealed class HybridAudioCodec(StageContext stage, HybridCodecGeometry model, string prefix = "audio_tokenizer.")
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly HybridStack _decoder = new(stage.Weights, prefix + "decoder.lfm.", model.Decoder);
    private readonly int[] _levels = model.Radices();

    internal Tensor Decode(Tensor codes)
    {
        using var scope = NewDisposeScope();
        var input = Embed(codes);
        if (input.size(0) == 0) return empty(0, ScalarType.Float32).MoveToOuterDisposeScope();
        return Project(Transform(input, new(0, model.Decoder.Layers))).MoveToOuterDisposeScope();
    }

    /// <summary>One input row contains the simultaneous codebook values of a frame, excluding the EOS row.</summary>
    internal Tensor Embed(Tensor codes)
    {
        if (codes.shape is not [var frames, var books] || books != model.Codebooks ||
            codes.dtype is not (ScalarType.Int64 or ScalarType.Int32) || frames > model.Decoder.Positions / model.FrameStack)
            throw new InvalidDataException("Invalid discrete frame shape.");
        using var scope = NewDisposeScope();
        var output = empty(frames * model.FrameStack, model.Decoder.Width, ScalarType.Float32);
        int step = Math.Max(1, stage.Limits.PrefillChunkTokens / model.FrameStack);
        for (long offset = 0; offset < frames; offset += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            long count = Math.Min(step, frames - offset);
            var symbols = codes.narrow(0, offset, count).to_type(ScalarType.Int64).contiguous();
            var latents = empty(count, books * _levels.Length, ScalarType.Float32);
            Unpack(MemoryMarshal.Cast<byte, long>(symbols.bytes), MemoryMarshal.Cast<byte, float>(latents.bytes),
                _levels, model.CodebookSize);
            if (latents.size(1) != model.QuantizerWidth)
                latents = _weights.Linear(latents, prefix + "quantizer.project_out");
            var embedding = _weights.Linear(latents, prefix + "from_quantizer");
            // Nearest-neighbour expansion by an integral ratio is a broadcast over the stack dimension.
            output.narrow(0, offset * model.FrameStack, count * model.FrameStack)
                .view(count, model.FrameStack, model.Decoder.Width).copy_(embedding.unsqueeze(1));
        }
        return output.MoveToOuterDisposeScope();
    }

    internal Tensor Transform(Tensor input, LayerRange layers) =>
        _decoder.TransformCausal(input, layers, stage.Limits.PrefillChunkTokens, stage.Cancellation);

    internal Tensor Project(Tensor hidden)
    {
        if (hidden.shape is not [var count, var width] || width != model.Decoder.Width ||
            count % model.FrameStack != 0 || count > model.Decoder.Positions)
            throw new InvalidDataException("Invalid spectral decoder shape.");
        using var scope = NewDisposeScope();
        if (count == 0) return empty(0, ScalarType.Float32).MoveToOuterDisposeScope();
        int tail = model.Fourier - model.Hop;
        long samples = checked(count * model.Hop);
        var signal = zeros(checked(samples + tail), ScalarType.Float32);
        var scale = zeros(samples + tail, ScalarType.Float32);
        var window = _weights.Optional(prefix + "decoder.istft.window") ?? hann_window(model.Fourier);
        var squared = window.square();
        int step = Math.Max(1, stage.Limits.SpeechFrameTile);
        for (long first = 0; first < count; first += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            long rows = Math.Min(step, count - first);
            var states = _decoder.FinalNorm(hidden.narrow(0, first, rows));
            var parts = _weights.Linear(states, prefix + "decoder.lin").chunk(2, -1);
            var spectrum = polar(parts[0].exp(), parts[1]);
            var frames = fft.irfft(spectrum, model.Fourier).mul_(window);
            long start = first * model.Hop, length = rows * model.Hop + tail;
            signal.narrow(0, start, length).add_(Overlap(frames, model.Hop));
            scale.narrow(0, start, length).add_(Overlap(squared.expand(rows, -1), model.Hop));
        }
        var values = signal.narrow(0, tail / 2, samples);
        var envelope = scale.narrow(0, tail / 2, samples);
        if (!envelope.gt(0).all().item<bool>()) throw new InvalidDataException("Invalid synthesis window overlap.");
        return values.div_(envelope).MoveToOuterDisposeScope();
    }

    internal static Tensor Overlap(Tensor rows, int hop)
    {
        using var scope = NewDisposeScope();
        long width = rows.size(1), length = checked((rows.size(0) - 1) * hop + width);
        var columns = rows.transpose(0, 1).unsqueeze(0);
        return F.fold(columns, (1, length), (1, width), stride: (1, hop)).flatten().MoveToOuterDisposeScope();
    }

    internal static void Unpack(ReadOnlySpan<long> codes, Span<float> output, ReadOnlySpan<int> levels, int size)
    {
        if (output.Length != checked(codes.Length * levels.Length))
            throw new InvalidDataException("Incorrect scalar quantizer vector length.");
        int index = 0;
        foreach (long symbol in codes)
        {
            if ((ulong)symbol >= (ulong)size) throw new InvalidDataException("Invalid scalar quantizer symbol.");
            int code = (int)symbol;
            foreach (int radix in levels)
            {
                var (quotient, digit) = Math.DivRem(code, radix);
                int half = radix / 2;
                output[index++] = (digit - half) / (float)half;
                code = quotient;
            }
        }
    }
}
