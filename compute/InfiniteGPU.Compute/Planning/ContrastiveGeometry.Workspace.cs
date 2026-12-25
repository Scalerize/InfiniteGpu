namespace InfiniteGPU.Compute.Planning;

public sealed partial record ContrastiveGeometry
{
    // Text lengths can be shorter than the position table. One IGPA frame
    // carries the text rows, visual vector, optional prompts and end positions.
    public long TransferBytes(int block, int labels)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == Blocks - 1) return 0;
        checked
        {
            if (block < Bridge) return 33L + (long)Frames * Vision.Positions * Vision.Width * sizeof(float);
            if (labels < 1) throw new InvalidDataException("A classification label is required.");
            long prompts = Video ? (long)(Vision.Positions - 1) * Projection : 1;
            long state = (long)labels * Text.Positions * Text.Width;
            return (Video ? 81L : 73L) + (state + Projection + prompts) * sizeof(float) + labels * sizeof(long);
        }
    }

    public long[] Workspace(int tile, int labels, long binaryBytes, int sourcePixels)
    {
        Validate();
        if (tile <= 0 || labels < 0 || !FeaturesOnly && labels == 0 || binaryBytes < 0 || sourcePixels < 0)
            throw new InvalidDataException("Invalid contrastive input dimensions.");
        checked
        {
            var bytes = new long[Blocks];
            long pixels = (long)ImageSize * ImageSize;
            long state = (long)Frames * Vision.Positions * Vision.Width;
            bytes[0] = binaryBytes + 8L * Math.Max(pixels, sourcePixels) +
                (3L * (Frames + 2L) * pixels + 5L * state) * sizeof(float);
            long vision = Layer(Frames, Video ? Vision.Positions + 1 : Vision.Positions, Vision.Width,
                Vision.Expansion, Vision.Heads, tile, false);
            long bridge = 4 * state + 12L * Projection;
            long prompts = 1;
            if (Temporal is { } time)
            {
                // One message exchanges information between frame tokens per visual layer.
                vision += state + Layer(1, Frames, Vision.Width, 0, Vision.Heads, tile, false);
                bridge += Layer(1, Frames, Projection, time.Expansion, time.Heads, tile, false);
                if (!FeaturesOnly)
                {
                    prompts = (long)(Vision.Positions - 1) * Projection;
                    bridge += state + (Frames + 1L) * prompts;
                }
            }
            if (Sigmoid) bridge += 4 * state + 12L * Vision.Expansion;
            Array.Fill(bytes, vision * sizeof(float), 1, Vision.Layers);
            bytes[Bridge] = bridge * sizeof(float);
            if (FeaturesOnly) return bytes;

            long text = (long)labels * Text.Positions * Text.Width;
            long carried = prompts + Projection + 2L * labels;
            bytes[Bridge] = Math.Max(bytes[Bridge], (carried + 4 * text + 4L * labels * Text.Positions) * sizeof(float));
            long language = Layer(labels, Text.Positions, Text.Width, Text.Expansion, Text.Heads, tile, !Sigmoid);
            Array.Fill(bytes, (language + carried) * sizeof(float), Bridge + 1, Text.Layers);
            long output = carried + 4 * text + 12L * Projection * labels;
            if (Temporal is { } prompt)
                output += 5 * prompts + 2L * Math.Min(tile, labels) * (Vision.Positions - 1) * prompt.PromptHeads +
                    10L * labels * prompt.PromptExpansion;
            bytes[^1] = output * sizeof(float);
            return bytes;
        }
    }

    private static long Layer(int batch, int length, int width, int expansion, int heads, int tile, bool causal)
    {
        checked
        {
            long rows = Math.Min(tile, length);
            long state = (long)batch * length * width;
            // Causal language attention uses the complete mask. The other
            // branches retain all keys and slice only the queries.
            long scores = 2L * batch * heads * length * (causal ? length : rows);
            long mlp = batch * rows * (4L * width + 10L * expansion);
            return Math.Max(10L * state + scores, 4L * state + mlp);
        }
    }
}
