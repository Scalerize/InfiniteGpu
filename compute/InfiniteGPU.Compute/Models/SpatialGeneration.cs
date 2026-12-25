using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed record SpatialGeneration(SpatialEncoderConfiguration Image, int Expansion,
    FlowConfiguration Generator, LiToConfiguration Decoder)
{
    public const string Implementation = "spatial_flow";
    internal const string Backbone = "backbone.";
    internal const string Projection = "patch_encoder.learnable_model.";
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        IgnoreReadOnlyProperties = true
    };
    [JsonIgnore] public int DecoderStart => checked(Image.Blocks + Generator.BlockCount);
    [JsonIgnore] public int Blocks => checked(DecoderStart + Decoder.BlockCount);

    internal static (string Vision, string Volume)? Components(JsonElement description, WeightSlice[] tensors)
    {
        if (!description.TryGetProperty("hyper_parameters", out var hyper) ||
            hyper.ValueKind != JsonValueKind.Object || !hyper.TryGetProperty("velocity_estimator_config", out _) ||
            !tensors.Any(t => t.Name == Projection + "weight")) return null;
        var (vision, _, _) = ImageFeatures(hyper);
        var query = tensors.SingleOrDefault(t => t.Name == LiToConfiguration.Voxel + "net.init_query");
        var output = tensors.SingleOrDefault(t => t.Name == LiToConfiguration.Voxel + "final_layer.linear.weight");
        if (query?.Dimensions is not [var side, var width, var height, _] || width != side || height != side ||
            output?.Dimensions is not [var channels, _]) throw new NotSupportedException(TensorProgram.Incomplete);
        return (vision, FormattableString.Invariant($"ss_dec_conv3d_{side}l{channels}"));
    }

    internal static (string Encoder, int Channels, int[] Levels) ImageFeatures(JsonElement hyper)
    {
        string name = hyper.GetProperty("patch_encoder_name").GetString() ?? "";
        int separator = name.LastIndexOf("_rgba_", StringComparison.Ordinal);
        int channels = 4;
        if (separator <= 0)
        {
            channels = 3;
            separator = name.LastIndexOf("_rgb_", StringComparison.Ordinal);
        }
        if (separator <= 0 || hyper.GetProperty("num_cond_views").GetInt32() != 1)
            throw new NotSupportedException(TensorProgram.Unknown);
        string[] fields = name[(separator + channels + 2)..].Split('_');
        var levels = new int[fields.Length];
        for (int i = 0; i < fields.Length; i++)
            if (!int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out levels[i]))
                throw new NotSupportedException(TensorProgram.Incomplete);
        return (name[..separator], channels, levels);
    }

    internal static PipelineNetwork Read(JsonElement root)
    {
        var config = root.GetProperty("spatial").Deserialize<SpatialGeneration>(Options)
            ?? throw new InvalidDataException(TensorProgram.Incomplete);
        config.Validate();
        var flow = config.Generator;
        return new(PipelineFamily.Spatial, config.Blocks - 2, flow.HiddenSize, flow.Expansion, flow.NumHeads,
            flow.Tokens, VisualLayers: config.Image.NumHiddenLayers) { Spatial = config };
    }

    public void Validate()
    {
        Image.Validate();
        Image.Grid(Expansion)?.Validate();
        Generator.Validate();
        Decoder.Validate();
        if (Expansion < 1 || Generator.NumLatent != Decoder.NumLatent || Generator.DimLatent != Decoder.DimLatent ||
            Generator.ConditionTokens != Image.Tokens ||
            Generator.DimCondition != checked((Image.LayerIndices.Length + 1) * Image.HiddenSize))
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = Blocks;
    }

    internal int BlockOf(string name)
    {
        if (name.StartsWith(Image.Stack, StringComparison.Ordinal))
            return AxialImageGeometry.LayerBlock(name, Image.Stack, Image.TotalLayers ?? Image.NumHiddenLayers,
                Image.NumHiddenLayers);
        if (name == Backbone + "embeddings.register_tokens" && Image.NumRegisterTokens == 0) return PipelineNetwork.Unused;
        if (name is Projection + "weight" or Projection + "bias" or "patch_encoder.learnable_paddings" or
            Backbone + "embeddings.cls_token" or Backbone + "embeddings.register_tokens" or
            Backbone + "embeddings.position_embeddings" or Backbone + "embeddings.patch_embeddings.projection.weight" or
            Backbone + "embeddings.patch_embeddings.projection.bias") return 0;
        int generator = Generator.BlockOf(name);
        if (generator >= 0) return checked(Image.Blocks + generator);
        int decoder = Decoder.BlockOf(name);
        return decoder >= 0 ? checked(DecoderStart + decoder) : PipelineNetwork.Unused;
    }

    public long TransferBytes(int block, int maxOutputMiB)
    {
        if ((uint)block >= (uint)Blocks) throw new ArgumentOutOfRangeException(nameof(block));
        if (block >= DecoderStart) return Decoder.TransferBytes(block - DecoderStart, maxOutputMiB);
        if (block >= Image.Blocks) return Generator.TransferBytes(block - Image.Blocks);
        checked
        {
            long features = (long)Image.Tokens * Image.HiddenSize * sizeof(float);
            if (block == Image.NumHiddenLayers) return 33L + (Image.LayerIndices.Length + 1L) * features;
            int retained = Image.LayerIndices.Count(i => i + 1 < block);
            return 13L + (2 + retained) * (20L + features);
        }
    }

    public long[] Workspace(int prefillChunkTokens, int maxOutputMiB, long maxImagePixels, long binaryBytes,
        long deferredImageBytes = 0)
    {
        if (prefillChunkTokens < 1 || maxImagePixels < 0 || binaryBytes < 0 || deferredImageBytes < 0)
            throw new ArgumentOutOfRangeException();
        var result = new long[Blocks];
        checked
        {
            long tokens = Image.Tokens;
            long map = tokens * Image.HiddenSize * sizeof(float);
            // Only the normalized RGBA pixels survive until the first weight read. Placement
            // already reserves the first block's convolution filters and positional tensors
            // throughout the lease. They can overlap the bitmap budget, never the projections.
            long source = binaryBytes + maxImagePixels * 4 + 12L * Image.Width;
            result[0] = 16L * Image.Width * Image.Height + Math.Max(source - deferredImageBytes, 7 * map);
            long rows = Math.Min(tokens, prefillChunkTokens);
            long scores = 2L * rows * tokens * Image.NumAttentionHeads * sizeof(float);
            long mlp = 2L * rows * Expansion * sizeof(float);
            var groups = Image.PositionTable == null ? default :
                HeadGroupPlan.ForImage(Image.Tokens, Image.HiddenSize, Image.NumAttentionHeads, Expansion, prefillChunkTokens);
            // The parallel learned projection stays live until the requested levels are joined.
            long layer = groups.Count == 0 ? 10 * map + Math.Max(mlp, scores) :
                map + groups.LayerElements(Image.Tokens, Image.HiddenSize, Expansion, prefillChunkTokens, 11) * sizeof(float);
            for (int i = 1; i < Image.Blocks; i++)
            {
                int retained = Image.LayerIndices.Count(level => level + 1 < i);
                result[i] = retained * map + layer;
            }
            result[Image.NumHiddenLayers] = Math.Max(result[Image.NumHiddenLayers],
                (3L * Image.LayerIndices.Length + 2) * map);
            for (int i = 0; i < Generator.BlockCount; i++)
                result[i + Image.Blocks] = Generator.WorkspaceBytes(i, prefillChunkTokens);
            for (int i = 0; i < Decoder.BlockCount; i++)
                result[i + DecoderStart] = Decoder.WorkspaceBytes(i, maxOutputMiB, prefillChunkTokens);
        }
        return result;
    }
}
