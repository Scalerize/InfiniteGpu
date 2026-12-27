using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public readonly record struct RenderExtent(int Width, int Height, int Frames, int TextLength, bool ImageConditioning);

public sealed record DiffusionWorkspace(long[] PeakBytes, long ConditioningBytes, long LatentBytes)
{
    internal long[]? Boundaries { get; init; }

    internal static long PromptPairBytes(long payload) => checked(payload + 5 * sizeof(int));

    /// <summary>Before a section completes the two branches retain their own
    /// lengths and an unfinished reduction adds one accumulator per branch.</summary>
    public long TransferBytes(int block, TensorSection? section)
    {
        long payload = TransferBytes(block);
        if (section == null || section is { Attention: false, Ends: true }) return payload;
        return checked(PromptPairBytes(payload) * (section.Ends ? 1 : 2));
    }

    public long TransferBytes(int block)
    {
        if ((uint)block >= (uint)PeakBytes.Length) throw new ArgumentOutOfRangeException(nameof(block));
        if (Boundaries != null) return Boundaries[block];
        if (block == PeakBytes.Length - 1) return 0;
        // Header, branch lengths and the optional encoded source frame.
        return checked((block < PeakBytes.Length - 2 ? ConditioningBytes : LatentBytes) + 128);
    }
}

/// <summary>Component dimensions from the weights we actually serve, independent of the requested resolution.</summary>
public sealed partial record DiffusionLayout(int SpatialScale, int TemporalScale, int OutputPatch, int PatchHeight,
    int PatchWidth, int LatentChannels, int VaeChannels, int ContextLength, int ContextWidth, int ContextHeads,
    int Channels, int Expansion, int Layers)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TemporalUnetLayout? TemporalUnet { get; init; }

    internal static DiffusionLayout Measure(IReadOnlyCollection<WeightSlice> tensors, DenoisingStack? path = null)
    {
        if (path?.Joint is { } joint) return joint.Layout(path);
        if (path?.DualStream is { } dual) return dual.Layout(path);
        if (path?.AudioVideo is { } coupled) return coupled.Layout(path);
        if (path?.Ltx is { } ltx) return ltx.Layout(path);
        if (path?.Packed is { } packed) return packed.Layout(path);
        var shapes = tensors.ToDictionary(t => t.Name, t => t.Dimensions, StringComparer.Ordinal);
        long[] Shape(string name, int minRank)
        {
            if (!shapes.TryGetValue(name, out var dimensions) || dimensions.Length < minRank ||
                dimensions.Any(d => d < 1 || d > int.MaxValue))
                throw new InvalidDataException($"Missing or invalid diffusion tensor {name}.");
            return dimensions;
        }

        int Scale(string marker)
        {
            int scale = 1;
            foreach (var name in shapes.Keys)
                if (name.StartsWith("vae.decoder.up_blocks.", StringComparison.Ordinal) &&
                    name.EndsWith(marker, StringComparison.Ordinal)) scale = checked(2 * scale);
            return scale;
        }

        checked
        {
            var decoder = Shape("vae.decoder.conv_out.weight", 4);
            var latent = Shape("vae.decoder.conv_in.weight", 4);
            int outputPatch = (int)Math.Sqrt(decoder[0] / 3);
            if (3L * outputPatch * outputPatch != decoder[0]) throw new InvalidDataException("Invalid RGB decoder.");
            int spatial = outputPatch * Scale(".upsamplers.0.conv.weight") * Scale(".upsampler.resample.1.weight")
                * Scale(".upsamplers.0.resample.1.weight");
            int temporal = Scale(".upsampler.time_conv.weight") * Scale(".upsamplers.0.time_conv.weight");
            if (path?.Parallel is { } parallel)
                return new(spatial, temporal, outputPatch, parallel.PatchHeight, parallel.PatchWidth, (int)latent[1],
                    (int)decoder[1], 0, path.TextWidth, path.TextHeads, path.Channels, path.Expansion, path.Layers)
                    { Denoising = path };
            int depth = shapes.Keys.Count(k => k.StartsWith("transformer.blocks.", StringComparison.Ordinal)
                && k.EndsWith(".attn2.to_k.weight", StringComparison.Ordinal));
            if (depth > 0)
            {
                var patch = Shape("transformer.patch_embedding.weight", 5);
                var ffn = Shape("transformer.blocks.0.ffn.net.0.proj.weight", 2);
                var embedding = Shape(path?.Embedding ?? "text_encoder.shared.weight", 2);
                var bias = Shape("text_encoder.encoder.block.0.layer.0.SelfAttention.relative_attention_bias.weight", 2);
                if (patch[2] != 1 || patch[1] != latent[1])
                    throw new NotSupportedException("Unsupported temporal or conditioning channels.");
                return new(spatial, temporal, outputPatch, (int)patch[3], (int)patch[4], (int)latent[1],
                    (int)decoder[1], 0, (int)embedding[1], (int)bias[1], (int)patch[0], (int)ffn[0], depth)
                    { Denoising = path };
            }

            var unet = Shape("unet.conv_in.weight", 4);
            var positions = Shape(shapes.ContainsKey("image_encoder.visual_projection.weight")
                ? "image_encoder.vision_model.embeddings.position_embedding.weight"
                : "text_encoder.text_model.embeddings.position_embedding.weight", 2);
            return new(spatial, temporal, outputPatch, 1, 1, (int)latent[1], (int)decoder[1],
                (int)positions[0], (int)positions[1], 0, (int)unet[0], 4 * (int)unet[0], 0);
        }
    }

    /// <summary>Estimate the active tensors for each schedulable block. Denoising iterations reuse their buffers.</summary>
    public DiffusionWorkspace Estimate(RenderExtent size, long binaryBytes, int tile = int.MaxValue, int imagePixels = 0)
    {
        checked
        {
            if (size.Width < 1 || size.Height < 1 || size.Frames < 1 || size.TextLength < 1 || binaryBytes < 0 ||
                tile < 1 || imagePixels < 0 ||
                size.Height % (SpatialScale * PatchHeight) != 0 || size.Width % (SpatialScale * PatchWidth) != 0 ||
                (size.Frames - 1) % TemporalScale != 0)
                throw new ArgumentException("Render dimensions do not align with the patch and compression factors.");

            long pixels = (long)size.Height * size.Width;
            long plane = pixels / SpatialScale / SpatialScale;
            if (Denoising?.Packed is { } packed)
                return packed.Workspace(Denoising, size, binaryBytes, plane, tile);
            long frames = (size.Frames - 1) / TemporalScale + 1L;
            long latent = frames * plane * LatentChannels;
            if (Denoising?.AudioVideo is { } coupled)
                return coupled.Workspace(Denoising, size, binaryBytes, latent, frames * plane, tile);
            if (Denoising?.Ltx is { } ltx)
                return ltx.Workspace(Denoising, size, binaryBytes, latent, frames * plane, tile);
            long context = ContextLength == 0 ? size.TextLength : ContextLength;
            long prompt = 2L * context * ContextWidth;
            long condition = prompt + (size.ImageConditioning ? plane * LatentChannels : 0L);
            // UMT5 uses explicit relative attention. CLIP and the denoisers use fused SDPA.
            long encoder = 16L * prompt + 2L * context * context * ContextHeads;
            if (TemporalUnet is { } unet)
                return unet.Estimate(this, size, condition, latent, binaryBytes + sizeof(float) * encoder, tile);
            long feature = pixels / OutputPatch / OutputPatch * VaeChannels;
            long encode = size.ImageConditioning ? 12L * feature + prompt + 12L * pixels : 0L;
            long tokens = frames * plane / PatchHeight / PatchWidth;
            long model = Layers > 0
                ? 2L * tokens * (22L * Channels + 3L * Expansion) + 4L * context * Layers * Channels
                : 2L * tokens * (24L * Channels + 4L * Expansion);
            // Solver history, noise and guidance prediction are live alongside the model state.
            long denoise = model + 16L * latent + condition;
            long decode = latent + (14L * feature + 12L * pixels) * size.Frames + 16L * pixels;
            if (Denoising != null)
                return Estimate(Denoising, size, binaryBytes, condition, latent, tokens, encode, decode, tile, imagePixels);
            long[] bytes =
            [
                binaryBytes + sizeof(float) * Math.Max(encoder, encode),
                sizeof(float) * denoise,
                sizeof(float) * decode
            ];
            return new(bytes, sizeof(float) * condition, sizeof(float) * latent);
        }
    }
}
