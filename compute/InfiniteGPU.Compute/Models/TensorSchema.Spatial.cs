using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? SpatialFlow()
    {
        if (!Has(SpatialGeneration.Projection + "weight") ||
            !Has(LiToConfiguration.Voxel + "net.init_query") ||
            !_config.TryGetProperty("hyper_parameters", out var hyper) ||
            !hyper.TryGetProperty("velocity_estimator_config", out _)) return null;

        var (_, channels, levels) = SpatialGeneration.ImageFeatures(hyper);
        var visual = Component("backbone_config");
        // The spatial extractor numbers transformer blocks from zero. The common grid
        // reserves level zero for the embedding, and returns intermediate features raw.
        var selected = Array.ConvertAll(levels, static n => checked(n + 1));
        var grid = visual.BindImageGrid(SpatialGeneration.Backbone, learned: true, selected, normalize: false)
            ?? throw new NotSupportedException(TensorProgram.Incomplete);
        if (grid.PatchHeight != grid.PatchWidth) throw new NotSupportedException(TensorProgram.Incomplete);
        Kernel(SpatialGeneration.Projection + "weight", grid.Channels, channels, grid.PatchHeight, grid.PatchWidth);
        ImageBias(SpatialGeneration.Projection.TrimEnd('.'), grid.Channels);
        Matrix("patch_encoder.learnable_paddings", grid.Prefix, grid.Channels);
        var image = new SpatialEncoderConfiguration(hyper.GetProperty("cond_width_px").GetInt32(),
            hyper.GetProperty("cond_height_px").GetInt32(), grid.PatchWidth, grid.Channels, selected[^1], grid.Heads,
            grid.Registers, levels, LayerNormEps: visual._config.TryGetProperty("layer_norm_eps", out var eps) ? eps.GetDouble() : 1e-6)
        {
            Stack = grid.Stack,
            TotalLayers = grid.Layers,
            Projections = grid.Projections,
            PositionTable = grid.PositionTable,
            HiddenAct = visual._config.TryGetProperty("hidden_act", out var activation) ? activation.GetString() ?? "gelu" : "gelu"
        };
        image.Validate();
        var generator = FlowConfiguration.FromWeights(_tensors.Values, hyper, image.Tokens);
        var decoder = LiToConfiguration.FromWeights(_tensors.Values, generator.NumLatent);
        var model = new SpatialGeneration(image, grid.Expansion, generator, decoder);
        model.Validate();
        Resolved["spatial"] = JsonSerializer.SerializeToNode(model, SpatialGeneration.Options);
        return Model(SpatialGeneration.Implementation, "image-to-3d");
    }
}
