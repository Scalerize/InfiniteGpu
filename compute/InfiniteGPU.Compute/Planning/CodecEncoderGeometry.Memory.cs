namespace InfiniteGPU.Compute.Planning;

public sealed record CodecBudget(long[] Peaks, long[] Transfers);

public sealed partial record CodecEncoderGeometry
{
    public int InputWindow(int tile) => Chunk > 0 ? Chunk : (int)Math.Min(Array.MaxLength,
        checked(((long)Tile(tile) + History + Future) * Hop));

    public CodecBudget Budget(int samples, int tile, long inputBytes, int windows = 1)
    {
        if (samples < 0 || inputBytes < 0 || windows < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            long rows = Math.Max(1, Frames(samples));
            long step = Tile(tile);
            long count = Chunk == 0 ? (rows + step - 1) / step :
                1L + (Math.Max(0L, (long)samples - Chunk) + ChunkStride - 1) / ChunkStride;
            long length = Chunk > 0 ? Chunk : Math.Min(rows, step + History + Future) * Hop;
            long total = Chunk > 0 ? count * Frames(Chunk) : rows + (count - 1) * (History + (long)Future);
            long headers = Parallel ? Math.Min(windows, count) : 1;
            int stride = Hop;
            long[] peaks = new long[Steps.Length], transfers = new long[Steps.Length];
            for (int i = 0; i < Steps.Length; i++)
            {
                var block = Steps[i];
                if (Continuous && block.Operation == CodecOperation.Memory)
                {
                    length = Math.Min(length, step);
                    total = rows;
                }
                if (Continuous && block.Operation == CodecOperation.Output)
                    length += block.Kernel - 1;
                long output = (length + block.Stride - 1) / block.Stride;
                stride /= block.Stride;
                long state = Math.Max(length * Math.Max(block.Input, block.Hidden), output * block.Width);
                long parameters = (long)Math.Max(block.Input, block.Hidden) * block.Kernel * block.Width;
                long temporal = length + (long)(block.Kernel - 1) * block.Dilation;
                // Include normalized weights, convolution columns, activations and residuals.
                long working = block.Operation == CodecOperation.Memory
                    ? 12 * state + 2L * block.Width
                    : 9 * state + output * block.Kernel * block.Input + temporal * block.Input + 2 * parameters;
                peaks[i] = working * sizeof(float);
                // One rank-three tensor, two Int32 interval bounds, and an optional LSTM skip.
                long values = total * stride * block.Width * sizeof(float);
                long frames = (4L + 20 + 12 + 8) * count + values;
                if (Carry(i)) frames += 20L * count + values;
                if (i + 1 < Steps.Length) transfers[i] = 9 * headers + frames;
                length = output;
            }
            peaks[0] += inputBytes;
            return new(peaks, transfers);
        }
    }
}
