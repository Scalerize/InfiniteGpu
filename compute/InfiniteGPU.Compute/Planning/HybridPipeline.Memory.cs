namespace InfiniteGPU.Compute.Planning;

public sealed record HybridWorkspace(long[] Peak, long[] Transfers)
{
    public int PromptTokens { get; init; }
    public int MediaTokens { get; init; }
}

public sealed partial record HybridPipeline
{
    /// <summary>Budget prompt rows, failed-to-fuse attention, prefix state and codec scratch separately.
    /// Projection weights and the tokenizer are added by the common planner.</summary>
    public HybridWorkspace Workspace(int promptBytes, int newTokens, int tile, int imagePixels, int imageSide,
        int videoFrames, int audioSeconds, int audioFrameTile, int outputSeconds, long binaryBytes,
        int minimumSampleRate = 8000, int maximumSampleRate = 96000, int sourcePixels = 0, HybridVisionBounds inputGrid = default,
        int compressedFrames = 0, int inputSamples = int.MaxValue)
    {
        if (promptBytes < 0 || newTokens < 1 || tile < 1 || binaryBytes < 0) throw new ArgumentOutOfRangeException();
        var peak = new long[Blocks];
        var transfer = new long[Blocks];
        var text = Model.Text.Geometry;
        int prompt, media;
        checked
        {
            long rows = promptBytes + 1L;
            if (Visual && Model.Folded is { } folded)
            {
                var bounds = folded.MaxGrid(imagePixels, imageSide, inputGrid);
                folded.Workspace(bounds, sourcePixels > 0 ? sourcePixels : imagePixels, tile, binaryBytes).CopyTo(peak, 0);
                for (int i = 0; i < folded.Blocks; ++i) transfer[i] = folded.TransferBytes(i, bounds);
                rows += bounds.TotalRows / folded.Merge / folded.Merge + 2L;
                rows += folded.Sampling.MarkerBytes(bounds.Groups);
            }
            else if (Visual)
            {
                var vision = Model.Vision!;
                var bounds = vision.MaxGrid(Video, imagePixels, imageSide, videoFrames, inputGrid.GroupRows);
                vision.Workspace(bounds, sourcePixels > 0 ? sourcePixels : imagePixels, tile, binaryBytes).CopyTo(peak, 0);
                for (int i = 0; i < vision.Blocks; i++) transfer[i] = vision.TransferBytes(i, bounds);
                rows += bounds.TotalRows / vision.Merge / vision.Merge + 2L;
                if (Video) rows += 32L * bounds.Groups;
            }
            if (Listening)
            {
                var audio = Model.Audio!;
                int capacity = WaveformBudget.ContextSamples(audio.Positions, Model.Stride, Model.Fourier, Model.Hop);
                int window = HybridAudioFilter.InputWindow(audioFrameTile, Model.Stride, Model.Fourier, Model.Hop);
                var input = WaveformBudget.Estimate(binaryBytes, Model.SampleRate, audioSeconds,
                    minimumSampleRate, maximumSampleRate, Math.Min(inputSamples, capacity), window, compressedFrames);
                int total = WaveformBudget.Frames(input.Samples, Model.Fourier, Model.Hop);
                int count = 1 + (total - 1) / Model.Stride;
                long frames = Math.Min(total, HybridAudioFilter.TileFrames(audioFrameTile, Model.Stride));
                long stem = frames * (Model.Fourier * 6L + Model.AudioChannels * (long)Model.MelFilters) +
                    (Model.Fourier / 2L + 1) * Model.MelFilters + 2L * (Model.Fourier + (frames - 1) * Model.Hop);
                long representation = (long)count * audio.Width;
                peak[0] = input.BufferBytes + sizeof(float) * (stem + representation);
                transfer[0] = Frame(count, audio.Width);
                for (int i = 0; i < audio.Layers; i++)
                {
                    peak[i + 1] = Stack(audio, i, 1, count, count, tile);
                    transfer[i + 1] = Frame(count, audio.Width);
                }
                peak[Bridge - 1] = sizeof(float) * count * (3L * audio.Width + 3L * text.Width);
                transfer[Bridge - 1] = Frame(count, text.Width);
                rows += count + 2L;
            }
            // A UTF-8 byte is an upper bound for byte-level BPE. Reserve control messages and a possible ASR instruction.
            prompt = (int)Math.Min(text.Positions, rows + 128);
            media = (int)Math.Min(text.Positions, rows - promptBytes + 128);
            int output = Speaking ? (int)Math.Min(newTokens, outputSeconds * (long)Model.Codec!.SampleRate / Model.Codec.FrameSamples) : newTokens;
            int context = (int)Math.Min(text.Positions, (long)prompt + output);
            peak[Bridge] = 4L * Frame(prompt, text.Width) + sizeof(int) * (long)prompt;
            transfer[Bridge] = Frame(prompt, text.Width);
            if (Feedback)
            {
                peak[Bridge] += Stack(text, 0, text.Layers, prompt, context, tile, feedback: true) +
                    sizeof(float) * (long)Model.Text.Vocabulary;
                transfer[Bridge] = 0;
            }
            else
            {
                for (int i = 0; i < text.Layers; i++)
                {
                    peak[Bridge + 1 + i] = Stack(text, i, 1, prompt, prompt, tile);
                    transfer[Bridge + 1 + i] = Frame(prompt, text.Width);
                }
                peak[Projection] = Frame(prompt, text.Width) * 2 + sizeof(float) * (long)Model.Text.Vocabulary;
            }
            if (Model.Text.Quantized)
            {
                long tileBytes = Math.Max(PipelinePlanner.ConversionBufferBytes,
                    sizeof(float) * (long)Math.Max(text.Expansion, text.Width));
                for (int i = Bridge; i <= Projection; ++i) peak[i] += 3 * tileBytes;
            }
            if (Speaking)
            {
                var books = Model.Codes!;
                var codec = Model.Codec!;
                int frames = Math.Max(1, output);
                // The non-causal depth operation sees every codebook, independent of the text prefill tile.
                peak[Bridge] += CodeWorkspace(books, frames);
                transfer[Bridge] = Frame(frames, books.Codebooks) + 32;
                int start = Bridge + 1;
                int n = frames * codec.FrameStack;
                int width = codec.Decoder.Width;
                peak[start] = sizeof(float) * (2L * n * width + (long)frames * (2L * codec.QuantizerWidth + width));
                transfer[start] = Frame(n, width);
                for (int i = 0; i < codec.Decoder.Layers; i++)
                {
                    peak[start + i + 1] = Stack(codec.Decoder, i, 1, n, n, tile);
                    transfer[start + i + 1] = Frame(n, width);
                }
                peak[^1] = sizeof(float) * n * (3L * width + 10L * codec.Fourier);
            }
        }
        return new(peak, transfer) { PromptTokens = prompt, MediaTokens = media };
    }

    internal static long CodeWorkspace(HybridCodeGeometry books, int frames) => checked(
        Stack(books.Depth, 0, books.Depth.Layers, books.Codebooks, books.Codebooks, books.Codebooks) +
        (long)books.Codebooks * (2L * frames + 3L * books.CodebookSize + 4L * books.Depth.Width +
            books.TextWidth) * sizeof(float) + 64L * frames);

    private static long Frame(int rows, int width) => checked(32L + (long)rows * width * sizeof(float));

    private static long Stack(HybridGeometry model, int start, int count, int rows, int context, int tile,
        bool feedback = false)
    {
        checked
        {
            long histories = 0, masks = 0;
            long active = Math.Min(tile, rows);
            long operation = active * (6L * model.Width + 4L * model.Expansion);
            long queries = (long)model.Heads * model.HeadWidth;
            long keys = (long)model.KeyValueHeads * model.HeadWidth;
            bool history = feedback || rows > tile;
            bool global = false, local = false;
            for (int i = start; i < start + count; i++)
            {
                // Generation reuses all layers at the next token. A complete sequence instead
                // sweeps one layer at a time, and requires no cache if it fits a single tile.
                long cache = history ? model.CacheElements(i, context) : 0;
                histories = feedback ? histories + cache : Math.Max(histories, cache);
                if (model.Operators[i] == 'c')
                {
                    long signal = model.Kernel - 1L;
                    operation = Math.Max(operation, (12L * active + 2 * signal) * model.Width);
                    continue;
                }
                bool sliding = model.Operators[i] == 's';
                long columns = sliding ? Math.Min(context, model.Window - 1L + active) : context;
                // Rotary tables and their masks are shared across layers of the same kind.
                if (sliding ? !local : !global)
                {
                    masks += active * (model.HeadWidth + (active > 1 ? columns : 0));
                    if (sliding) local = true; else global = true;
                }
                long projections = active * (3L * model.Width + 6 * queries + 4 * keys);
                long joined = sliding && history && context >= model.Window ? 2 * columns * keys : 0;
                long scores = 2L * active * columns * model.Heads;
                operation = Math.Max(operation, projections + joined + scores);
            }
            return (histories + masks + operation + 2L * rows * model.Width) * sizeof(float);
        }
    }
}
