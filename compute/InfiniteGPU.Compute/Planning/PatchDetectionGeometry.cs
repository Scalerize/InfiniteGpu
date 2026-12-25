using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public PatchDetectionGeometry? PatchDetection { get; init; }
}

/// <summary>Object queries share the entire encoder with patch and CLS tokens. Only the
/// final query rows are forwarded to the classification and box regression heads.</summary>
public sealed partial record PatchDetectionGeometry(string Root, int GridHeight, int GridWidth, int Patch, int Width,
    int Expansion, int Layers, int Heads, int Queries, int Classes, int ClassLayers, int BoxLayers, int HeadWidth,
    string? Positions, PatchDetectionResize Resize)
{
    internal const string Implementation = "yolos";
    internal static readonly JsonSerializerOptions Options = new()
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, IgnoreReadOnlyProperties = true };

    [JsonIgnore] public int Blocks => checked(Layers + 2);
    [JsonIgnore] public int InitialTokens => checked(1 + GridHeight * GridWidth + Queries);

    internal static PipelineNetwork Read(JsonElement element) =>
        (element.Deserialize<PatchDetectionGeometry>(Options)
            ?? throw new InvalidDataException("Missing patch detection geometry.")).Network();

    internal PipelineNetwork Network()
    {
        Validate();
        return new(PipelineFamily.Vision, Layers, Width, Expansion, Heads, InitialTokens)
            { PatchDetection = this };
    }

    public void Validate()
    {
        if (Root == null || GridHeight < 1 || GridWidth < 1 || Patch < 1 || Width < 1 || Expansion < 1 ||
            Layers < 1 || Heads < 1 || Width % Heads != 0 || Queries < 1 || Classes < 2 ||
            ClassLayers < 1 || BoxLayers < 1 || HeadWidth < Width || Resize == null ||
            Positions != null && (Layers < 2 || Positions != Root + "encoder.interpolation.mid_position_embeddings" &&
                Positions != Root + "encoder.mid_position_embeddings"))
            throw new InvalidDataException("Invalid patch detection geometry.");
        Resize.Validate();
        _ = InitialTokens;
        _ = Blocks;
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith("class_labels_classifier.layers.", StringComparison.Ordinal) ||
            name.StartsWith("bbox_predictor.layers.", StringComparison.Ordinal)) return Blocks - 1;
        if (!name.StartsWith(Root, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var path = name.AsSpan(Root.Length);
        if (path is "embeddings.cls_token" or "embeddings.detection_tokens" or "embeddings.position_embeddings" ||
            path.StartsWith("embeddings.patch_embeddings.projection.", StringComparison.Ordinal)) return 0;
        if (path.StartsWith("layernorm.", StringComparison.Ordinal)) return Blocks - 1;
        const string prefix = "encoder.layer.";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        path = path[prefix.Length..];
        int stop = path.IndexOf('.');
        if (stop <= 0 || !int.TryParse(path[..stop], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            (uint)index >= (uint)Layers) throw new InvalidDataException("Invalid patch encoder index.");
        return index + 1;
    }

    private long Rows(int maxImagePixels, int maxImageSide) =>
        checked(1L + Queries + Resize.PixelBound(maxImagePixels, maxImageSide) / Patch / Patch);

    public long TransferBytes(int block, int maxImagePixels, int maxImageSide)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block == Blocks - 1) return 0;
        long rows = block == Layers ? Queries : Rows(maxImagePixels, maxImageSide);
        // IGPA header, original dimensions and grid (I32[4]), then one FP32 sequence.
        return checked(61L + rows * Width * sizeof(float));
    }

    public long[] Workspace(long binaryBytes, int maxImagePixels = 0, int maxImageSide = 0, int tile = int.MaxValue,
        int sourcePixels = 0)
    {
        if (binaryBytes < 0 || maxImagePixels < 0 || maxImageSide < 0 || tile < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            long pixels = Resize.PixelBound(maxImagePixels, maxImageSide);
            long length = Rows(maxImagePixels, maxImageSide);
            long state = length * Width;
            long rows = Math.Min(tile, length);
            var bytes = new long[Blocks];
            bytes[0] = binaryBytes + 8L * Math.Max(pixels, sourcePixels > 0 ? sourcePixels : maxImagePixels) + (8 * pixels + 7 * state) * sizeof(float);
            long attention = 2L * rows * length * Heads;
            long mlp = rows * (4L * Expansion + 3L * Width);
            Array.Fill(bytes, (10 * state + Math.Max(mlp, attention)) * sizeof(float), 1, Layers);
            bytes[^1] = (long)Queries * (6L * HeadWidth + 4L * Classes + 16) * sizeof(float);
            return bytes;
        }
    }
}
