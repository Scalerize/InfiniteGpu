using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Local attention and patch merging over either image patches or time/frequency features.</summary>
public sealed partial record WindowGeometry(string Root, int Resolution, int StrideY, int StrideX, int Window,
    int[] Depths, int[] Channels, int[] Heads, int[] Expansions, bool Acoustic, int TextLayers, int TextWidth,
    int TextHeads, int TextExpansion, int TextPositions)
{
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public int ProjectionWidth { get; init; }
    public int AudioProjectionHidden { get; init; }
    public int TextProjectionHidden { get; init; }
    public int MelBands { get; init; }
    public bool Fusion { get; init; }
    internal AudioPatchSettings? Filter { get; init; }
    internal bool TextOnly { get; init; }
    internal bool WithText => TextLayers > 0;
    private int Bridge => TextOnly ? 0 : checked(Depth + 1);
    private int Terminal => checked(Bridge + (WithText ? TextLayers + 1 : 0));
    public int Depth => Image?.Outputs is { Length: > 0 } outputs ? outputs[^1].Block : Depths.Sum();
    public int Height => (Resolution - 1) / StrideY + 1;
    public int Width => ((Image?.Width ?? Resolution) - 1) / StrideX + 1;
    public string Groups => Root + (Acoustic ? "layers." : "encoder.layers.");

    internal static PipelineNetwork Read(JsonElement root)
    {
        var shape = root.GetProperty("window_geometry").Deserialize<WindowGeometry>(Options)
            ?? throw new InvalidDataException("Missing local attention layout.");
        shape.ValidateImage();
        int blocks = shape.Image != null ? Math.Max(0, shape.ImageBlocks - 2) :
            checked(shape.Depth + (shape.TextLayers > 0 ? 1 + shape.TextLayers : 0));
        return new(PipelineFamily.Windowed, blocks, Math.Max(shape.Channels.Max(), shape.TextWidth),
            Math.Max(shape.Expansions.Max(), shape.TextExpansion), Math.Max(shape.Heads.Max(), shape.TextHeads),
            Math.Max(checked(shape.Width * shape.Height), shape.TextPositions), VisualLayers: shape.Depth, Windows: shape);
    }

    public int Index(int group)
    {
        if ((uint)group >= Depths.Length) throw new InvalidDataException("Unknown local attention stage.");
        int offset = 1;
        foreach (int previous in Depths.AsSpan(0, group)) offset = checked(offset + previous);
        return offset;
    }

    internal WindowGeometry WithProcessor(JsonElement source)
    {
        var settings = source.ValueKind == JsonValueKind.Undefined ? new AudioPatchSettings() :
            source.Deserialize<AudioPatchSettings>(Options) ?? throw new InvalidDataException("Invalid audio processor.");
        settings.Validate(MelBands);
        return this with { Filter = settings };
    }

    public long AudioWorkspace(int samples, int frames) => !Acoustic || TextOnly ? 0 :
        (Filter ?? new AudioPatchSettings()).Workspace(samples, Fusion, frames);

    public int AudioWindow(int frames) => !Acoustic || TextOnly ? 0 :
        (Filter ?? new AudioPatchSettings()).InputWindow(frames);

    internal PipelineNetwork Select(PipelineNetwork network, string task)
    {
        if (task == "zero-shot-audio-classification" && WithText)
            return network with { SpeechTask = task };
        if (task == "feature-extraction" && WithText)
            return network with
            {
                SpeechTask = task, Layers = TextLayers, Width = TextWidth, Expansion = TextExpansion,
                Heads = TextHeads, Positions = TextPositions, VisualLayers = 0, SampleRate = 0,
                Windows = this with { TextOnly = true }
            };
        if (task != "audio-feature-extraction") throw new InvalidDataException("Unknown acoustic output.");
        return network with
        {
            SpeechTask = task, Layers = Depth, Width = Channels.Max(), Expansion = Expansions.Max(),
            Heads = Heads.Max(), Positions = checked(Width * Height),
            Windows = this with { TextLayers = 0, TextWidth = 0, TextHeads = 0, TextPositions = 0, TextExpansion = 0 }
        };
    }

    public (long Height, long Width, int Channels) PatchesAfter(int block)
    {
        int group = 0, end = Depths[0];
        long height = Height, width = Width;
        // The last attention block of a group also performs the following patch merge.
        while (group + 1 < Depths.Length && block >= end)
        {
            height = (height + 1) / 2;
            width = (width + 1) / 2;
            end = checked(end + Depths[++group]);
        }
        return (height, width, Channels[group]);
    }

    /// <summary>One grid before projection, then an optional audio vector and one sequence per label.</summary>
    public long TransferBytes(int block, int labels, int maxTextTokens)
    {
        if (Image != null) return ImageTransferBytes(block);
        if ((uint)block > (uint)Terminal || labels < 0 || maxTextTokens < 1)
            throw new ArgumentOutOfRangeException();
        if (block == Terminal) return 0;
        checked
        {
            if (block < Bridge)
            {
                var (height, width, channels) = PatchesAfter(block);
                return 37L + height * width * channels * sizeof(float);
            }
            long projection = TextOnly ? 0 : 20L + (long)ProjectionWidth * sizeof(float);
            long rows = Math.Min(TextPositions, maxTextTokens);
            return 9L + projection + (TextOnly ? 1 : labels) * (24L + rows * TextWidth * sizeof(float));
        }
    }

    public long[] Workspace(int labels, long binaryBytes, int maxTextTokens = int.MaxValue)
    {
        if (labels < 0 || binaryBytes < 0 || maxTextTokens < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            if (Image != null) return ImageWorkspace(binaryBytes, 0, int.MaxValue, Image.Classes == 0);
            var bytes = new long[Terminal + 1];
            if (!TextOnly) ReservePatches(bytes, binaryBytes);
            if (WithText)
            {
                long rows = Math.Min(TextPositions, maxTextTokens);
                long working = rows * (8L * TextWidth + 2L * TextExpansion + 2L * rows * TextHeads);
                // Labels run sequentially through the text tower. Only the head keeps projected
                // vectors, then concatenates them once to compute the normalized distribution.
                for (int i = Bridge; i < bytes.Length; ++i)
                    bytes[i] += sizeof(float) * working;
                long projection = ProjectionWidth > 0 ? ProjectionWidth : TextWidth;
                bytes[^1] += sizeof(float) * (2L * TextProjectionHidden + 3 * projection +
                    (TextOnly ? 1 : labels) * (2 * projection + 3));
            }
            return bytes;
        }
    }

    private void ReservePatches(long[] bytes, long binaryBytes)
    {
        checked
        {
            long h = Height, w = Width;
            bytes[0] = binaryBytes + sizeof(float) * ((Fusion ? 16L : 4L) * h * w * Channels[0] +
                (Acoustic ? 32L : 16L) * Resolution * Resolution);
            for (int i = 0; i < Depths.Length; ++i)
            {
                long n = ((w + Window - 1) / Window) * ((h + Window - 1) / Window) * Window * Window;
                long vectors = n * (12L * Channels[i] + 2 * Expansions[i]);
                long scores = 3L * n * Heads[i] * Window * Window;
                Array.Fill(bytes, sizeof(float) * (vectors + scores), Index(i), Depths[i]);
                if (i < Depths.Length - 1)
                {
                    h = (h + 1) / 2;
                    w = (w + 1) / 2;
                }
            }
            bytes[Depth + 1] = sizeof(float) * (4 * h * w * Channels[^1] + 2L * AudioProjectionHidden +
                3L * ProjectionWidth);
        }
    }
}
