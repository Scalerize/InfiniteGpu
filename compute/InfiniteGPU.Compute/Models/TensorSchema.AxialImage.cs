using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? AxialImage(string root, bool learned = false)
    {
        var grid = BindImageGrid(root, learned);
        if (grid == null) return null;
        Resolved["axial_image"] = JsonSerializer.SerializeToNode(grid, AxialImageGeometry.Options);
        string implementation = learned ? AxialImageGeometry.Learned : AxialImageGeometry.Implementation;
        return grid.Classifier == null ? Model(implementation, "image-feature-extraction") :
            Model(implementation, "image-classification", "image-feature-extraction");
    }

    // Embedded consumers select levels explicitly. Their own projection or reconstruction
    // head runs after these features, so no standalone classifier is assigned to them.
    private AxialImageGeometry? BindImageGrid(string root, bool learned, int[]? selected = null, bool normalize = true,
        bool embedded = false)
    {
        string? stack = new[] { "layer.", "model.layer.", "encoder.layer.", "layers.", "model.layers." }
            .Select(name => root + name).FirstOrDefault(name => Has(name + "0.layer_scale1.lambda1") ||
                Has(name + "0.layer_scale2.lambda1") || Has(name + "0.mlp.weights_in.weight"));
        if (stack == null) return null;
        string stem = root + "embeddings.";
        string projection = stem + (learned ? "patch_embeddings.projection" : "patch_embeddings");
        var kernel = Shape(projection + ".weight", 4);
        int width = (int)kernel[0];
        var image = ImageDimensions("image_size", 224, 224);
        var patch = ImageDimensions("patch_size", (int)kernel[2], (int)kernel[3]);
        if (kernel[1] != 3 || patch.Height != kernel[2] || patch.Width != kernel[3] ||
            !Shape(stem + "cls_token", 3).AsSpan().SequenceEqual([1L, 1, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        ImageBias(projection, width);
        int registers = ImageRegisters(stem, width);
        double theta = learned ? 1 : RotaryBase();
        var table = learned ? ImageGrid(stem, image.Height / patch.Height, image.Width / patch.Width, width, registers) : null;

        var names = LayerNames(stack + "0.");
        int layers = Count(stack, ".attention." + names.Query + ".weight");
        int expansion = (int)Shape(stack + "0.mlp." + names.Contract + ".weight", 2)[1];
        Dimension("num_channels", 3);
        Dimension("num_hidden_layers", layers);
        Dimension("hidden_size", width);
        // Ratio-based exports can carry a generic intermediate_size which isn't used
        // by their MLP. Packed SwiGLU also rounds the projected width to an alignment.
        if (!learned) Dimension("intermediate_size", expansion);
        Attention("num_attention_heads", width);
        if (ImageOption(learned ? "use_swiglu_ffn" : "use_gated_mlp", names.Gated) != names.Gated)
            throw new NotSupportedException(TensorProgram.Incomplete);

        for (int i = 0; i < layers; ++i)
        {
            string layer = stack + i + ".";
            if (LayerNames(layer) != names) throw new NotSupportedException(TensorProgram.Incomplete);
            ImageNorm(layer + "norm1", width);
            ImageNorm(layer + "norm2", width);
            Vector(layer + "layer_scale1.lambda1", width);
            Vector(layer + "layer_scale2.lambda1", width);
            ImageLinear(layer + "attention." + names.Query, width, width);
            ImageLinear(layer + "attention." + names.Key, width, width);
            ImageLinear(layer + "attention." + names.Value, width, width);
            ImageLinear(layer + "attention." + names.Output, width, width);
            if (names.FeedForward == ImageFeedForward.Gated) ImageLinear(layer + "mlp.gate_proj", expansion, width);
            int incoming = names.FeedForward == ImageFeedForward.Packed ? checked(expansion * 2) : expansion;
            ImageLinear(layer + "mlp." + names.Expand, incoming, width);
            ImageLinear(layer + "mlp." + names.Contract, width, expansion);
        }
        bool backbone = embedded || selected != null || FeatureBackbone;
        int[] levels = selected ?? (backbone ? ImageLevels(layers) : [layers]);
        var geometry = new AxialImageGeometry(root, stack, image.Height, image.Width, patch.Height, patch.Width,
            width, expansion, Number("num_attention_heads"), layers, registers, theta, names.FeedForward, backbone,
            !backbone || normalize && ImageOption("apply_layernorm", true), ImageOption("reshape_hidden_states", true),
            ImageOption("return_class_token", false), levels, names.Nested, table,
            selected == null && !embedded ? ImageHead(width) : null);
        geometry.Validate();
        if (geometry.FinalNorm) ImageNorm(geometry.FinalNormName, width);
        Default("layer_norm_eps", learned ? 1e-6 : 1e-5);
        return geometry;
    }

    private ImageProjectionNames LayerNames(string layer)
    {
        bool nested = Has(layer + "attention.attention.query.weight");
        string path = layer + "mlp.";
        bool packed = Has(path + "weights_in.weight");
        bool split = Has(path + "up_proj.weight");
        bool dense = Has(path + "fc1.weight");
        bool gate = Has(path + "gate_proj.weight");
        if (nested == Has(layer + "attention.q_proj.weight") || gate && !split ||
            (packed ? 1 : 0) + (split ? 1 : 0) + (dense ? 1 : 0) != 1)
            throw new NotSupportedException(TensorProgram.Incomplete);
        return new(packed ? ImageFeedForward.Packed : dense ? ImageFeedForward.Dense :
            gate ? ImageFeedForward.Gated : ImageFeedForward.UpDown, nested);
    }
}
