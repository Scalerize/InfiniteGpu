using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public PatchVideoGeometry? PatchVideo { get; init; }
}

public enum PatchVideoAttention { Tubelets, Joint, Divided, Spatial }

/// <summary>Tubelets use sinusoidal or learned positions. Frame projections sum spatial and
/// temporal tables. Divided layers apply temporal attention before spatial attention.</summary>
public sealed record PatchVideoGeometry(string Root, PatchVideoAttention Attention, int ImageSize, int NumFrames,
    int Depth, int PatchHeight, int PatchWidth, int Width, int Expansion, int Heads, int Layers, int Classes,
    bool Sinusoidal = false)
{
    internal static readonly JsonSerializerOptions Options = new()
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, IgnoreReadOnlyProperties = true };

    public VideoAttentionGrid? Grid { get; init; }
    // Some encoders normalize only the pooled vector for classification.
    // Their feature path ends with the final transformer block itself.
    public bool NoOutputNorm { get; init; }
    [JsonIgnore] public int Patches => checked((ImageSize / PatchHeight) * (ImageSize / PatchWidth));
    [JsonIgnore] public int PrefixTokens => Sinusoidal || Grid != null ? 0 : 1;
    [JsonIgnore] public bool Independent => Attention == PatchVideoAttention.Spatial;
    [JsonIgnore] public int Tokens => checked(Patches * (Independent ? 1 : NumFrames / Depth) + PrefixTokens);
    [JsonIgnore] public int Blocks => checked(Layers + (NoOutputNorm && Classes == 0 ? 1 : 2) + (Grid?.PoolLayers ?? 0));

    public PatchVideoGeometry Features() => Classes == 0 ? this :
        this with { Classes = 0, Grid = Grid == null ? null : new(0, 0, 0) };

    internal static PipelineNetwork Read(JsonElement element)
    {
        var model = element.Deserialize<PatchVideoGeometry>(Options)
            ?? throw new InvalidDataException("A video patch geometry is required.");
        model.Validate();
        return new(PipelineFamily.Vision, model.Layers, model.Width, model.Expansion, model.Heads, model.Tokens)
            { PatchVideo = model };
    }

    public void Validate()
    {
        if (Root == null || !Enum.IsDefined(Attention) || Depth < 1 || Depth > NumFrames ||
            Attention != PatchVideoAttention.Tubelets && (Depth != 1 || Sinusoidal) || PatchWidth < 1 || PatchHeight < 1 ||
            ImageSize < PatchWidth || ImageSize < PatchHeight || Width < 1 || Expansion < 1 ||
            Heads < 1 || Width % Heads != 0 || Layers < 1 || Classes < 0 || NoOutputNorm && !Sinusoidal)
            throw new InvalidDataException("Invalid video patch geometry.");
        Grid?.Validate(this);
        _ = Tokens;
        _ = Blocks;
    }

    internal int BlockOf(string name)
    {
        if (Grid != null) return Grid.BlockOf(this, name);
        if (name is "classifier.weight" or "classifier.bias") return Classes > 0 ? Blocks - 1 : PipelineNetwork.Unused;
        if (name is "fc_norm.weight" or "fc_norm.bias") return Sinusoidal && Classes > 0 ? Blocks - 1 : PipelineNetwork.Unused;
        if (!name.StartsWith(Root, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var path = name.AsSpan(Root.Length);
        if (path is "embeddings.cls_token" or "embeddings.position_embeddings" or "embeddings.time_embeddings" ||
            path.StartsWith("embeddings.patch_embeddings.projection.", StringComparison.Ordinal)) return 0;
        if (path is "layernorm.weight" or "layernorm.bias") return Blocks - 1;
        const string prefix = "encoder.layer.";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return PipelineNetwork.Unused;
        var suffix = path[prefix.Length..];
        int dot = suffix.IndexOf('.');
        if (dot <= 0 || !int.TryParse(suffix[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            (uint)index >= (uint)Layers) throw new InvalidDataException("Invalid video encoder layer.");
        return index + 1;
    }

    public long TransferBytes(int block, int windows = 1)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (windows < 1) throw new ArgumentOutOfRangeException(nameof(windows));
        if (block == Blocks - 1) return 0;
        long state = checked((long)Tokens * Width * sizeof(float));
        // Independent frames carry two timeline integers. Repeated samples share one frame.
        if (Independent) return checked(9L * Math.Min(windows, NumFrames) + NumFrames * (44 + state));
        // IGPA header, FP32[1, tokens, width] and the scalar shared with VisionTransformer.
        return checked(45 + state);
    }

    internal long AttentionWorkspace(TensorSection section, int tile)
    {
        checked
        {
            bool spatial = section.Second(true);
            long length = spatial ? Patches + 1L : NumFrames;
            long batch = spatial ? 1 : Math.Min(Patches, Math.Max(1, tile / NumFrames));
            long active = batch * length, rows = Math.Min(tile, length);
            long scores = 2L * active * rows * section.Count;
            long projected = 5L * active * section.Count * (Width / Heads);
            // The input, prior sum and contribution survive across patch batches.
            // temporal_dense consumes the completed sum one batch at a time.
            return (3L * Tokens * Width + 5L * active * Width + projected + scores) * sizeof(float);
        }
    }

    public long[] Workspace(int tile, long binaryBytes, long sourcePixels, bool features = false)
    {
        if (tile < 1 || binaryBytes < 0 || sourcePixels < 0) throw new ArgumentOutOfRangeException();
        checked
        {
            long state = (long)Tokens * Width;
            long pixels = (long)ImageSize * ImageSize;
            long[] bytes = new long[Blocks];
            // Only a tubelet of processed pixels is live. BGR and RGBA views share one frame.
            bytes[0] = binaryBytes + 7 * Math.Max(pixels, sourcePixels) +
                (state + (12 + 9L * Depth) * pixels + 3L * Patches * Width) * sizeof(float);
            if (Grid != null)
            {
                Grid.Workspace(this, bytes, tile, features);
                return bytes;
            }
            int length = Attention == PatchVideoAttention.Divided ? Math.Max(NumFrames, Patches + 1) : Tokens;
            long rows = Math.Min(tile, Tokens);
            long active = Math.Max(rows, length);
            long scores = 2L * rows * length * Heads;
            long mlp = rows * (10L * Expansion + 4L * Width);
            long layer = 2 * state + Math.Max(8 * active * Width + scores, mlp);
            Array.Fill(bytes, layer * sizeof(float), 1, Layers);
            long frames = Independent ? NumFrames : 1;
            // Independent frames retain a nested JSON sequence. A joint token
            // grid has a rectangular output and can use the streamed matrix writer.
            long output = features || Classes == 0
                ? Independent ? 64 * frames * state + 4 * state * sizeof(float) : FeatureMatrixFile.Workspace(state, Width, 4)
                : (4 * state + 3L * Classes) * sizeof(float) + 1024 * frames;
            bytes[^1] = Math.Max(bytes[^1], output);
            return bytes;
        }
    }
}
