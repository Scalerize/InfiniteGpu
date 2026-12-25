using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram PatchImage(string root, long[] patch, string path, bool nested)
    {
        int width = (int)patch[0], height = (int)patch[2], columns = (int)patch[3];
        string stem = root + "embeddings.";
        bool extra = Has(stem + "distillation_token");
        bool twins = Has("cls_classifier.weight") || Has("distillation_classifier.weight");
        if (patch[1] != 3 || twins && (!extra || Has("classifier.weight")) ||
            !Shape(stem + "cls_token", 3).AsSpan().SequenceEqual([1L, 1, width]) ||
            extra && !Shape(stem + "distillation_token", 3).AsSpan().SequenceEqual([1L, 1, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        ImageBias(stem + "patch_embeddings.projection", width);
        var kernel = ImageDimensions("patch_size", height, columns);
        var table = Shape(stem + "position_embeddings", 3);
        long count = table[1] - (extra ? 2 : 1);
        int side = _config.TryGetProperty("image_size", out _) ? 0 : SquareRoot(count);
        var image = ImageDimensions("image_size", checked(side * height), checked(side * columns));
        if (kernel.Height != height || kernel.Width != columns || table[0] != 1 || table[2] != width ||
            image.Height < height || image.Width < columns ||
            (long)(image.Height / height) * (image.Width / columns) != count)
            throw new NotSupportedException(TensorProgram.Incomplete);

        var stack = new PatchImageStack(path, nested, image.Height, height, extra, twins);
        string layers = root + stack.Path;
        var names = stack.Projections;
        int depth = Count(layers, ".attention." + names.Query + ".weight");
        int expansion = (int)Shape(layers + "0." + stack.Expand + ".weight", 2)[0];
        Dimension("num_channels", 3);
        Dimension("hidden_size", width);
        Dimension("num_hidden_layers", depth);
        Dimension("intermediate_size", expansion);
        Attention("num_attention_heads", width);
        for (int i = 0; i < depth; ++i)
        {
            string layer = $"{layers}{i}.";
            BindPatchLayer(layer, width, expansion, stack: stack);
        }
        ImageNorm(root + "layernorm", width);
        string head = twins ? "cls_classifier" : "classifier";
        int classes = twins || Has(head + ".weight") ? (int)Shape(head + ".weight", 2)[0] : 0;
        if (classes > 0) ImageLinear(head, classes, width);
        if (twins) ImageLinear("distillation_classifier", classes, width);

        var geometry = new PatchImageGeometry(root, image.Width, columns, width, expansion, depth,
            Number("num_attention_heads"), classes, true, true, false, stack);
        Resolved["patch_image"] = JsonSerializer.SerializeToNode(geometry, PatchImageGeometry.Options);
        Resolved["image_size"] = image.Width;
        Resolved["patch_size"] = columns;
        string implementation = extra ? "deit" : "vit";
        return classes == 0 ? Model(implementation, "image-feature-extraction") :
            Model(implementation, "image-classification", "image-feature-extraction");
    }
}
