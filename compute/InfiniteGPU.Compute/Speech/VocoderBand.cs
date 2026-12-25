namespace InfiniteGPU.Compute.Speech;

/// <summary>Width, time expansion and still required context after one operation on a predicted timeline.</summary>
public readonly record struct VocoderBand(int Channels, int Scale, int Margin, int Kernel)
{
    public long MaximumRows(int tile) => checked((long)tile * Scale + 2L * Margin);

    /// <summary>The duration is only known on the predicting worker. Bound a stream of any
    /// number of passages by the output and activation budgets. A cut must fit at least one frame.</summary>
    public long MaximumTransfer(long maximumFrames, int tile, long limit)
    {
        if (maximumFrames < 1 || tile < 1 || limit < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            long core = (long)Channels * Scale * sizeof(float);
            long minimum = 9 + 44 + core;
            if (limit < minimum) return minimum;
            // Each passage has one header. Every additional tile consumes a full tile's
            // worth of time and contributes at most two context intervals.
            long overhead = Math.Max(44L, (44L + 2L * Margin * Channels * sizeof(float) + tile - 1) / tile);
            long bytes = core + overhead;
            return maximumFrames > (limit - 9) / bytes ? limit : 9 + maximumFrames * bytes;
        }
    }

    /// <summary>Exact IGPA bytes for a single passage, excluding the stream's one-time header.</summary>
    public long TransferBytes(long frames, int tile)
    {
        if (frames < 1 || tile < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            long count = 1 + (frames - 1) / tile;
            long rows = frames * Scale;
            long step = (long)tile * Scale;
            long last = rows - (count - 1) * step;
            long left = Edges(0, step, count);
            long right = Edges(last, step, count - 1);
            // Tensor count, two descriptors for ranks 3 and 1, two Int32 interval bounds.
            return count * (4 + 20 + 12 + 8) + (rows + left + right) * Channels * sizeof(float);
        }
    }

    private long Edges(long first, long step, long count)
    {
        checked
        {
            long linear = first >= Margin ? 0 : Math.Min(count, 1 + (Margin - first - 1) / step);
            return first * linear + linear * (linear - 1) / 2 * step + (count - linear) * Margin;
        }
    }

    internal long Workspace(VocoderBand input, int tile, int hidden)
    {
        checked
        {
            long rows = input.MaximumRows(tile);
            long width = Math.Max(input.Channels, Channels);
            long values = rows * width;
            long output = rows * (Scale / input.Scale) * Channels;
            long work = Math.Max(values, output);
            if (hidden > 0) work = Math.Max(work, rows * hidden);
            // Include the retained input, two convolution column buffers, residuals and branch sum.
            return (8L + 2L * Kernel) * work * sizeof(float);
        }
    }
}
