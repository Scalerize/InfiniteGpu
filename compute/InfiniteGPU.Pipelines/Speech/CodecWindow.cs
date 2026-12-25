using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Bounds are expressed in output frames even before the strided convolutions.</summary>
internal static class CodecWindow
{
    internal static WaveformTile Read(WaveformSource tracks, CodecEncoderGeometry shape, int tile, ref int offset)
    {
        int samples = tracks.Length;
        if (shape.Chunk > 0)
        {
            int start = offset, begin = shape.Frames(offset);
            // Skip sub-hop intervals that contain no new output row. Stop at the first padded
            // chunk, whose left edge need not coincide with a multiple of the encoder hop.
            if (shape.ChunkStride < shape.Hop && (long)start + shape.Chunk < samples)
            {
                long edge = Math.Min((long)begin * shape.Hop, (long)samples - shape.Chunk + shape.ChunkStride - 1);
                start += (int)((edge - start) / shape.ChunkStride * shape.ChunkStride);
            }
            offset = start + (long)shape.Chunk >= samples ? samples : checked(start + shape.ChunkStride);
            if (shape.Frames(offset) == shape.Frames(samples)) offset = samples;
            var input = Slice(tracks, start, shape.Chunk);
            if (shape.Normalize)
            {
                var gain = input.mean([1L], keepdim: true).square().mean([2L], keepdim: true).sqrt_().add_(1e-8);
                input.div_(gain);
            }
            return new(input, 0, shape.Frames(offset) - begin);
        }

        int rows = shape.Frames(samples), row = shape.Frames(offset);
        int count = Math.Min(tile, rows - row);
        int first = Math.Max(0, row - shape.History);
        long end = Math.Min(rows, (long)row + count + shape.Future) * shape.Hop;
        // The periodic encoder pads to a hop boundary. Causal strided convolutions instead
        // reflect the true last sample before applying each successive stride.
        int length = checked((int)((shape.Snake ? end : Math.Min(end, samples)) - (long)first * shape.Hop));
        offset = (int)Math.Min(samples, (long)(row + count) * shape.Hop);
        return new(Slice(tracks, first * shape.Hop, length), row - first, count);
    }

    private static Tensor Slice(WaveformSource tracks, int start, int length)
    {
        var input = empty(1, tracks.Channels, length, dtype: ScalarType.Float32);
        var values = MemoryMarshal.Cast<byte, float>(input.bytes);
        int valid = Math.Min(tracks.Length - start, length);
        for (int channel = 0; channel < tracks.Channels; channel++)
        {
            tracks.Read(start, valid, channel).CopyTo(values);
            values.Slice(valid, length - valid).Clear();
            values = values[length..];
        }
        return input;
    }

    internal static WaveformTile Read(ActivationStream source, CodecEncoderGeometry shape, int block, int tile)
    {
        var previous = shape.Steps[block - 1];
        long stride = 1;
        for (int i = block; i < shape.Steps.Length; i++) stride *= shape.Steps[i].Stride;
        bool trimmed = shape.Continuous && previous.Operation == CodecOperation.Memory;
        long max = shape.Chunk > 0 ? shape.Frames(shape.Chunk) :
            trimmed ? tile : (long)tile + shape.History + shape.Future;
        var window = WaveformTile.Read(source, shape.Carry(block - 1), previous.Width, checked(max * stride));
        long rows = window.Value.size(2);
        int first = window.First, count = window.Count;
        if ((long)first + count > (rows + stride - 1) / stride ||
            first > (shape.Chunk > 0 ? 0 : shape.History) ||
            count > (shape.Chunk > 0 ? shape.Frames(shape.Chunk) : tile) ||
            trimmed && (first != 0 || rows != count))
            throw new InvalidDataException("Invalid codec context.");
        return window;
    }
}
