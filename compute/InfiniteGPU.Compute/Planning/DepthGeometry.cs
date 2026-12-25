using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

public sealed record DepthGeometry(int PatchSize, int Levels, int FusionChannels, int HeadChannels)
{
    public AxialImageGeometry? Backbone { get; init; }
    public int[] ProjectionWidths { get; init; } = [];
    public int[] Upsampling { get; init; } = [];
    public int ProjectionChannels { get; init; }
    public int LastFusion { get; init; }

    internal static PipelineNetwork Read(JsonElement config, PipelineNetwork backbone)
    {
        var grid = backbone.AxialImage;
        var scales = config.GetProperty("reassemble_factors");
        int levels = scales.GetArrayLength();
        int last = config.TryGetProperty("head_in_index", out var index) ? index.GetInt32() : -1;
        if (last < 0) last += levels;
        var depth = new DepthGeometry(config.GetProperty("patch_size").GetInt32(), levels,
            config.GetProperty("fusion_hidden_size").GetInt32(), config.GetProperty("head_hidden_size").GetInt32())
        {
            Backbone = grid,
            ProjectionWidths = config.TryGetProperty("neck_hidden_sizes", out var widths) ?
                widths.EnumerateArray().Select(i => i.GetInt32()).ToArray() : [],
            Upsampling = scales.EnumerateArray().Select(i => checked((int)Math.Max(1, i.GetDouble()))).ToArray(),
            ProjectionChannels = config.TryGetProperty("head_projection_channels", out var head) ? head.GetInt32() : 0,
            LastFusion = last
        };
        if ((uint)last >= (uint)levels || grid != null && (grid.Levels.Length != levels || depth.ProjectionChannels < 1 ||
            depth.ProjectionWidths.Length != levels || depth.ProjectionWidths.Any(c => c < 1)))
            throw new InvalidDataException("Incompatible depth reconstruction layers.");
        // The shared grid supplies the encoder only. A single terminal assignment owns
        // its optional final normalization, the feature pyramid and the depth prediction.
        return backbone with { Depth = depth, AxialImage = null, Layers = grid?.Levels[^1] ?? backbone.Layers };
    }

    internal int BlockOf(string name, int last)
    {
        var grid = Backbone ?? throw new InvalidDataException("Missing depth backbone.");
        if (name.StartsWith(grid.Root, StringComparison.Ordinal)) return grid.BlockOf(name);
        if (name.StartsWith("neck.fusion_stage.layers.0.residual_layer1.", StringComparison.Ordinal) ||
            PipelineNetwork.Layer(name, "neck.fusion_stage.layers.") is int index && index > LastFusion)
            return PipelineNetwork.Unused;
        return name.StartsWith("head.", StringComparison.Ordinal) || name.StartsWith("neck.", StringComparison.Ordinal)
            ? last : PipelineNetwork.Unused;
    }

    public long? TransferBytes(int block, int pixelBudget)
    {
        if (Backbone is not { } grid) return null;
        if ((uint)block > (uint)(grid.Levels[^1] + 1)) throw new ArgumentOutOfRangeException(nameof(block));
        if (block > grid.Levels[^1]) return 0;
        // IGPA header, int32[4] raster dimensions, current [1,N,C] and earlier levels.
        long state = checked(Sequence(pixelBudget) * grid.Channels * sizeof(float));
        return checked(41L + (1 + grid.Levels.Count(i => i < block)) * (20L + state));
    }

    private long Sequence(int pixels)
    {
        long area = checked((long)PatchSize * PatchSize);
        if (area < 1 || pixels < area) throw new ArgumentOutOfRangeException(nameof(pixels));
        return checked((Backbone?.Prefix ?? 1L) + pixels / area);
    }

    public long[] Workspace(PipelineNetwork model, int pixelBudget, int imagePixels, long binaryBytes,
        int tile = int.MaxValue, int imageSide = int.MaxValue)
    {
        if (tile < 1 || imagePixels < 0 || binaryBytes < 0 || imageSide < 1) throw new ArgumentOutOfRangeException();
        checked
        {
            long length = Sequence(pixelBudget), rows = Math.Min(tile, length);
            long state = length * model.Width;
            long attention = 12 * state + 2 * rows * length * model.Heads;
            long projection = 2 * state + rows * (4L * model.Width + 11L * model.Expansion);
            long layer = Math.Max(attention, projection);
            if (Backbone != null && length <= int.MaxValue)
            {
                var plan = HeadGroupPlan.ForImage((int)length, model.Width, model.Heads, model.Expansion, tile);
                if (plan.Count != 0)
                {
                    // Smaller inputs may still run unsplit. Budget the largest
                    // dense grid and the largest grouped grid independently.
                    long dense = HeadGroupPlan.DenseImageLimit(model.Width, model.Expansion, tile);
                    long direct = Math.Max(12 * dense * model.Width + 2 * rows * dense * model.Heads,
                        2 * dense * model.Width + rows * (4L * model.Width + 11L * model.Expansion));
                    layer = Math.Max(direct, plan.LayerElements((int)length, model.Width, model.Expansion, tile, 11));
                }
            }
            long[] bytes = new long[model.Blocks];
            long positions = Backbone?.PositionTable is { } grid ? (long)grid.Rows * grid.Columns * model.Width : state;
            bytes[0] = binaryBytes + 4L * imagePixels + 24L * pixelBudget + (6 * state + positions) * sizeof(float);
            int retained = 0;
            for (int i = 1; i < bytes.Length - 1; i++)
            {
                if (Backbone == null) retained = Levels;
                else if (retained < Levels && Backbone.Levels[retained] == i - 1) retained++;
                bytes[i] = (retained * state + layer) * sizeof(float);
            }
            long saved = state * Levels * sizeof(float);
            bytes[^1] = Backbone == null ? saved + 4L * pixelBudget * (FusionChannels + 3L * HeadChannels) + imagePixels * 10L :
                Reconstruction(length - Backbone.Prefix, saved, pixelBudget, imagePixels, tile, imageSide);
            return bytes;
        }
    }

    private long Reconstruction(long patches, long saved, long pixels, int imagePixels, int tile, int imageSide)
    {
        checked
        {
            // Levels may be retained together. Reassembly and fusion happen sequentially.
            long pyramid = 0, largest = 0, bridge = 0;
            for (int i = 0; i < Levels; i++)
            {
                long plane = patches * Upsampling[i] * Upsampling[i];
                long fused = plane * FusionChannels;
                largest = Math.Max(largest, fused);
                pyramid += fused;
                bridge = Math.Max(bridge, (patches + 2 * plane) * ProjectionWidths[i] + fused);
            }
            long assemble = 2 * saved + (pyramid + bridge) * sizeof(float);
            long fuse = (pyramid + 9 * largest + 8 * largest) * sizeof(float);
            // The final convolution reads one vertical halo on either side of each strip.
            long width = Math.Min(imageSide, pixels / PatchSize);
            long strip = StripPixels(pixels, width, PatchSize, tile);
            long head = ((ProjectionChannels + 1L) * pixels + 4 * largest +
                strip * (2L * ProjectionChannels + 3L * HeadChannels)) * sizeof(float);
            long png = pixels * sizeof(float) + 10L * imagePixels;
            return Math.Max(Math.Max(assemble, fuse), Math.Max(head, png));
        }
    }

    public static long StripPixels(long pixels, long width, int patchSize, int tile)
    {
        if (pixels <= 0 || width <= 0 || tile <= 0 || patchSize <= 0) throw new ArgumentOutOfRangeException();
        long target = Math.Min(pixels, checked((long)tile * patchSize * patchSize));
        return Math.Min(pixels, checked(Math.Max(target, width) + 2 * width));
    }
}
