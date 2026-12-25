using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram DenseDepth()
    {
        var visual = Component("backbone_config");
        var grid = visual.BindImageGrid("backbone.", learned: true, embedded: true);
        if (grid == null || grid.PatchHeight != grid.PatchWidth)
            throw new NotSupportedException(TensorProgram.Incomplete);
        visual.Resolved["axial_image"] = JsonSerializer.SerializeToNode(grid, AxialImageGeometry.Options);
        visual.Resolved["model_type"] = AxialImageGeometry.Learned;
        visual.Resolved["patch_size"] = grid.PatchWidth;
        visual.Resolved["image_size"] = grid.Width;
        visual.Resolved["out_indices"] = JsonSerializer.SerializeToNode(grid.Levels);
        int levels = Count("neck.convs.", ".weight");
        if (grid.Levels.Length != levels || !_config.TryGetProperty("reassemble_factors", out var factors) ||
            factors.ValueKind != JsonValueKind.Array || factors.GetArrayLength() != levels)
            throw new NotSupportedException(TensorProgram.Incomplete);
        var head = Shape("head.conv1.weight", 4);
        int channels = (int)head[1], projection = (int)head[0], hidden = (int)Shape("head.conv3.weight", 4)[1];
        int selected = Number("head_in_index", -1);
        if (selected < 0) selected += levels;
        if ((uint)selected >= (uint)levels) throw new NotSupportedException(TensorProgram.Incomplete);
        int[] widths = new int[levels];
        for (int i = 0; i < levels; ++i)
        {
            string key = $"neck.reassemble_stage.layers.{i}.";
            int width = widths[i] = (int)Shape(key + "projection.weight", 4)[0];
            Filter(key + "projection", width, grid.Channels, 1);
            Filter($"neck.convs.{i}", channels, width, 3);
            if (factors[i].ValueKind != JsonValueKind.Number || !factors[i].TryGetDouble(out double factor) ||
                !(factor > 0) || !double.IsFinite(factor)) throw new NotSupportedException(TensorProgram.Incomplete);
            double stride = factor < 1 ? 1 / factor : factor;
            if (stride != Math.Truncate(stride) || stride > int.MaxValue)
                throw new NotSupportedException(TensorProgram.Incomplete);
            if (factor != 1) Filter(key + "resize", width, width, factor < 1 ? 3 : (int)stride);
            if (i > selected) continue;
            string fusion = $"neck.fusion_stage.layers.{i}.";
            Filter(fusion + "projection", channels, channels, 1);
            for (int r = i == 0 ? 2 : 1; r <= 2; r++)
            for (int n = 1; n <= 2; n++)
                Filter(fusion + $"residual_layer{r}.convolution{n}", channels, channels, 3);
        }
        Filter("head.conv1", projection, channels, 3);
        Filter("head.conv2", hidden, projection, 3);
        Filter("head.conv3", 1, hidden, 1);
        Dimensions("neck_hidden_sizes", widths);
        Dimension("head_projection_channels", projection);
        Dimension("fusion_hidden_size", channels);
        Dimension("head_hidden_size", hidden);
        Dimension("patch_size", grid.PatchWidth);
        Apply("backbone_config", visual);
        return Model("depth_anything", "depth-estimation");

        void Filter(string path, int output, int input, int kernel)
        {
            Kernel(path + ".weight", output, input, kernel, kernel);
            ImageBias(path, output);
        }
    }
}
