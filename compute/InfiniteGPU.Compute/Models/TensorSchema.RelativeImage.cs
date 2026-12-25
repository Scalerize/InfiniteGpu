using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram RelativeImage(string root, long[] patch)
    {
        int width = (int)patch[0], size = (int)patch[2];
        string stem = root + "embeddings.";
        if (patch[1] != 3 || !Shape(stem + "cls_token", 3).AsSpan().SequenceEqual([1L, 1, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        string encoder = root + "encoder.";
        string layers = encoder + "layer.";
        int depth = Count(layers, ".attention.attention.query.weight");
        int expansion = (int)Shape(layers + "0.intermediate.dense.weight", 2)[0];
        int heads = Number("num_attention_heads");
        bool absolute = Has(stem + "position_embeddings");
        int side = Number("image_size") / size;
        if (side == 0 && absolute) side = SquareRoot(Shape(stem + "position_embeddings", 3)[1] - 1);
        const string table = "relative_position_bias.relative_position_bias_table";
        string global = encoder + table;
        string local = layers + "0.attention.attention." + table;
        if (side == 0 && (Has(global) || Has(local)))
            side = (SquareRoot(Shape(Has(global) ? global : local, 2)[0] - 3) + 1) / 2;
        if (side <= 0) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("image_size", checked(side * size));
        Dimension("intermediate_size", expansion);
        int tokens = checked(side * side + 1);
        long positions = checked((2L * side - 1) * (2L * side - 1) + 3);
        if (absolute && !Shape(stem + "position_embeddings", 3).AsSpan().SequenceEqual([1L, tokens, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);

        BindBias(encoder);
        for (int i = 0; i < depth; i++)
        {
            string layer = $"{layers}{i}.";
            string attention = layer + "attention.attention.";
            BindBias(attention);
            BindPatchLayer(layer, width, expansion);
            if (Has(layer + "lambda_1") || Has(layer + "lambda_2"))
            {
                Vector(layer + "lambda_1", width);
                Vector(layer + "lambda_2", width);
            }
        }
        bool norm = Has(root + "layernorm.weight");
        if (Has(root + "pooler.layernorm.weight")) ImageNorm(root + "pooler.layernorm", width);
        if (norm) ImageNorm(root + "layernorm", width);
        int classes = Has("classifier.weight") ? (int)Shape("classifier.weight", 2)[0] : 0;
        var geometry = new PatchImageGeometry(root, checked(side * size), size, width, expansion, depth, heads,
            classes, absolute, norm, AnyEnding(table));
        Resolved["patch_image"] = JsonSerializer.SerializeToNode(geometry, PatchImageGeometry.Options);
        if (classes == 0) return Model("beit", "image-feature-extraction");
        ImageLinear("classifier", classes, width);
        return Model("beit", "image-classification", "image-feature-extraction");

        void BindBias(string path)
        {
            if (!Has(path + table)) return;
            Matrix(path + table, positions, heads);
            string index = path + "relative_position_bias.relative_position_index";
            if (!_tensors.TryGetValue(index, out var tensor)) return;
            if (tensor.DType is not ("I32" or "I64") || tensor.Dimensions.Aggregate(1L, (n, v) => checked(n * v)) != (long)tokens * tokens)
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
    }
}
