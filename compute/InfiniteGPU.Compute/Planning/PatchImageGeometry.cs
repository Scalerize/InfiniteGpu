using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public PatchImageGeometry? PatchImage { get; init; }
}

/// <summary>The attention naming scheme is independent of the number of input or output tokens.</summary>
public sealed record PatchImageStack(string Path, bool Nested, int Height, int PatchHeight, bool Distillation, bool TwinHeads)
{
    [JsonIgnore] public ImageProjectionNames Projections => new(ImageFeedForward.Dense, Nested);
    [JsonIgnore] public string Expand => Nested ? "intermediate.dense" : "mlp.fc1";
    [JsonIgnore] public string Contract => Nested ? "output.dense" : "mlp.fc2";
}

/// <summary>A CLS token, optional distillation token, an image patch grid and independently placeable attention layers.
/// A checkpoint without a classification or final normalization layer ends at its last encoder
/// block. Shared displacement tables are needed only on workers evaluating attention.</summary>
public sealed record PatchImageGeometry(string Root, int ImageSize, int Patch, int Width, int Expansion, int Layers,
    int Heads, int Classes, bool Absolute, bool FinalNorm, bool RelativeBias, PatchImageStack? Stack = null)
{
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    [JsonIgnore] public int Side => ImageSize / Patch;
    [JsonIgnore] public int Height => Stack?.Height ?? ImageSize;
    [JsonIgnore] public long Pixels => (long)Height * ImageSize;
    [JsonIgnore] public int Rows => Height / (Stack?.PatchHeight ?? Patch);
    [JsonIgnore] public int Tokens => checked(Side * Rows + (Stack?.Distillation == true ? 2 : 1));
    [JsonIgnore] public int Blocks => checked(Layers + (FinalNorm || Classes > 0 ? 2 : 1));

    internal static PipelineNetwork Read(JsonElement element)
    {
        var shape = element.Deserialize<PatchImageGeometry>(Options)
            ?? throw new InvalidDataException("Missing image patch geometry.");
        if (shape.Patch <= 0 || shape.ImageSize < shape.Patch || shape.Width < 1 || shape.Expansion < 1 ||
            shape.Layers < 1 || shape.Heads < 1 || shape.Width % shape.Heads != 0 || shape.Classes < 0 ||
            shape.Stack == null && shape.ImageSize % shape.Patch != 0 ||
            shape.Stack is { } stack && (string.IsNullOrEmpty(stack.Path) || stack.PatchHeight < 1 ||
                stack.Height < stack.PatchHeight || !shape.Absolute || !shape.FinalNorm ||
                stack.TwinHeads && (!stack.Distillation || shape.Classes == 0)))
            throw new InvalidDataException("Invalid image patch geometry.");
        return new(PipelineFamily.Vision, shape.Blocks - 2, shape.Width, shape.Expansion, shape.Heads, shape.Tokens)
            { PatchImage = shape };
    }

    internal int BlockOf(string name)
    {
        if (Classes > 0 && (Stack?.TwinHeads == true
                ? name.StartsWith("cls_classifier.", StringComparison.Ordinal) ||
                    name.StartsWith("distillation_classifier.", StringComparison.Ordinal)
                : name.StartsWith("classifier.", StringComparison.Ordinal))) return Blocks - 1;
        if (!name.StartsWith(Root, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var path = name.AsSpan(Root.Length);
        if (path is "embeddings.cls_token" or "embeddings.position_embeddings" ||
            Stack?.Distillation == true && path is "embeddings.distillation_token" ||
            path.StartsWith("embeddings.patch_embeddings.projection.", StringComparison.Ordinal)) return 0;
        if (RelativeBias && path.StartsWith("encoder.relative_position_bias.", StringComparison.Ordinal)) return PipelineNetwork.Shared;
        if (FinalNorm && path.StartsWith("layernorm.", StringComparison.Ordinal) ||
            Stack == null && Classes > 0 && path.StartsWith("pooler.layernorm.", StringComparison.Ordinal)) return Blocks - 1;
        string prefix = Stack?.Path ?? "encoder.layer.";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        path = path[prefix.Length..];
        int stop = path.IndexOf('.');
        if (stop <= 0 || !int.TryParse(path[..stop], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            (uint)index >= (uint)Layers) throw new InvalidDataException("Invalid patch layer index.");
        return checked(1 + index);
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        return block == Blocks - 1 ? 0 : checked(45L + (long)Tokens * Width * sizeof(float));
    }

    public long[] Workspace(long binaryBytes, int imagePixels = 0, int tile = int.MaxValue, bool features = false)
    {
        if (binaryBytes < 0 || imagePixels < 0 || tile < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            long length = Tokens, state = length * Width;
            long pixels = Pixels;
            var bytes = new long[Blocks];
            bytes[0] = binaryBytes + 8L * Math.Max(pixels, imagePixels) + (6 * pixels + 4 * state) * sizeof(float);
            var plan = Stack == null || RelativeBias ? default : HeadGroupPlan.ForImage(Tokens, Width, Heads, Expansion, tile);
            long scratch = plan.Count == 0 ? LayerWorkspace(length, Width, Heads, Expansion, tile, RelativeBias)
                : plan.LayerElements(Tokens, Width, Expansion, tile, 11) * sizeof(float);
            Array.Fill(bytes, scratch, 1, Layers);
            long terminal = features || Classes == 0 ? FeatureMatrixFile.Workspace(state, Width, 4) :
                (4 * state + 4L * Classes) * sizeof(float);
            bytes[^1] = Math.Max(bytes[^1], terminal);
            return bytes;
        }
    }

    // Image and spectrogram patches share the same tiled query and feed-forward operations.
    internal static long LayerWorkspace(long length, int width, int heads, int expansion, int tile, bool relativeBias)
    {
        checked
        {
            long rows = Math.Min(tile, length);
            // Masks, gather indices (I64), and the native SDPA math fallback may coexist.
            long attention = rows * length * (relativeBias ? 6L * heads + 4 : 2L * heads);
            long feedForward = rows * (4L * expansion + 3L * width);
            return (10 * length * width + Math.Max(attention, feedForward)) * sizeof(float);
        }
    }
}
