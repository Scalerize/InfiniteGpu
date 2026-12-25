using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private void Dimensions(string name, int[] actual)
    {
        if (!_config.TryGetProperty(name, out var current) || current.ValueKind == JsonValueKind.Null)
            Resolved[name] = JsonSerializer.SerializeToNode(actual);
        else if (current.ValueKind != JsonValueKind.Array || current.GetArrayLength() != actual.Length ||
                 !current.EnumerateArray().Select(v => v.GetInt32()).SequenceEqual(actual))
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private int[] LevelParameters(string name, int count)
    {
        if (!_config.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != count)
            throw new NotSupportedException(TensorProgram.Incomplete);
        var values = list.EnumerateArray().Select(v => v.GetInt32()).ToArray();
        if (values.Any(v => v < 1)) throw new NotSupportedException(TensorProgram.Incomplete);
        return values;
    }

    private void Vector(string name, long size)
    {
        if (Shape(name, 1)[0] != size) throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private void Kernel(string name, long output, long input, int height, int width)
    {
        if (!Shape(name, 4).AsSpan().SequenceEqual([output, input, height, width]))
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private TensorProgram Pyramid(PyramidNames names)
    {
        int levels = names.Grouped ? Count(names.Root + "stages.", ".patch_embeddings.proj.weight") :
            Count(names.Root + "encoder.patch_embeddings.", ".proj.weight");
        int[] heads = LevelParameters("num_attention_heads", levels);
        _ = LevelParameters("strides", levels);
        int[] widths = new int[levels], depths = new int[levels], patches = new int[levels],
            reductions = new int[levels], expansions = new int[levels];
        int previous = 3;
        for (int i = 0; i < levels; ++i)
        {
            string embedding = names.Patch(i);
            long[] patch = Shape(embedding + ".proj.weight", 4);
            int width = widths[i] = (int)patch[0];
            patches[i] = (int)patch[2];
            if (patch[1] != previous || patch[2] != patch[3] || patch[2] % 2 == 0 || width % heads[i] != 0)
                throw new NotSupportedException(TensorProgram.Incomplete);
            Vector(embedding + ".layer_norm.weight", width);
            Vector(names.Norm(i) + ".weight", width);
            string start = names.Layer(i);
            depths[i] = Count(start, names.Query + ".weight");
            string reduction = start + "0" + names.Shrink + ".weight";
            int ratio = reductions[i] = Has(reduction) ? (int)Shape(reduction, 4)[2] : 1;
            int expanded = expansions[i] = (int)Shape(start + "0" + names.Expand + ".weight", 2)[0];
            for (int layer = 0; layer < depths[i]; ++layer)
            {
                string prefix = start + layer;
                Vector(prefix + names.FirstNorm + ".weight", width);
                Vector(prefix + names.SecondNorm + ".weight", width);
                Matrix(prefix + names.Query + ".weight", width, width);
                Matrix(prefix + names.Key + ".weight", width, width);
                Matrix(prefix + names.Value + ".weight", width, width);
                Matrix(prefix + names.Output + ".weight", width, width);
                if (ratio > 1)
                {
                    Kernel(prefix + names.Shrink + ".weight", width, width, ratio, ratio);
                    Vector(prefix + names.ShrinkNorm + ".weight", width);
                }
                else if (Has(prefix + names.Shrink + ".weight")) throw new NotSupportedException(TensorProgram.Incomplete);
                Matrix(prefix + names.Expand + ".weight", expanded, width);
                Kernel(prefix + PyramidNames.Spatial + ".weight", expanded, 1, 3, 3);
                Matrix(prefix + names.Reduce + ".weight", width, expanded);
            }
            previous = width;
        }
        Dimensions("depths", depths);
        Dimensions("patch_sizes", patches);
        Dimensions("hidden_sizes", widths);
        Dimensions("sr_ratios", reductions);
        Dimensions("projection_sizes", expansions);
        Dimension("num_encoder_blocks", levels);
        Resolved["tensor_root"] = names.Root;
        Resolved["grouped_stages"] = names.Grouped;
        int fusion = 0, outputs = 0, categories = 0;
        var tasks = new List<string>();
        if (Has("decode_head.classifier.weight"))
        {
            long[] classifier = Shape("decode_head.classifier.weight", 4);
            outputs = (int)classifier[0];
            fusion = (int)classifier[1];
            if (outputs > 1 << 24) throw new NotSupportedException("The class index exceeds the RGB mask format.");
            Dimension("decoder_hidden_size", fusion);
            for (int i = 0; i < levels; i++) Matrix(names.Projection(i) + ".weight", fusion, widths[i]);
            Kernel("decode_head.linear_fuse.weight", fusion, (long)fusion * levels, 1, 1);
            foreach (string key in new[] { "weight", "bias", "running_mean", "running_var" })
                Vector("decode_head.batch_norm." + key, fusion);
            Kernel("decode_head.classifier.weight", outputs, fusion, 1, 1);
            tasks.Add("image-segmentation");
        }
        if (Has("classifier.weight"))
        {
            categories = checked((int)Shape("classifier.weight", 2)[0]);
            Matrix("classifier.weight", categories, widths[^1]);
            if (Has("classifier.bias")) Vector("classifier.bias", categories);
            tasks.Add("image-classification");
        }
        Resolved["classification_channels"] = categories;
        Resolved["fusion_width"] = fusion;
        Resolved["output_channels"] = outputs;
        tasks.Add("image-feature-extraction");
        return Model("segformer", tasks.ToArray());
    }
}
