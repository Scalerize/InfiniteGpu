using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class AxialImageChecks
{
    // Gather by explicit coordinates. Production uses permute/reshape and tiled SDPA instead.
    private static Expected Windows(StageContext stage, WindowGeometry grid)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var config = Configuration.Read<WindowConfiguration>(stage.Model);
        var weights = stage.Weights;
        var model = grid.Image!;
        var names = grid.Projections;
        var pixels = new ImageProcessor(stage, config.ImageSettings).Load(model.Width, targetHeight: grid.Resolution);
        string prefix = grid.Root + "embeddings.";
        string projection = prefix + "patch_embeddings.projection";
        var padded = nn.functional.pad(pixels, new long[] { 0, grid.Width * grid.StrideX - model.Width,
            0, grid.Height * grid.StrideY - grid.Resolution });
        var patch = nn.functional.conv2d(padded, weights[projection + ".weight"], weights.Optional(projection + ".bias"),
            [grid.StrideY, grid.StrideX]);
        var x = weights.Norm(patch.flatten(2).transpose(1, 2), prefix + "norm", 1e-5);
        if (model.PositionTable) x = x + weights[prefix + "position_embeddings"];
        int h = grid.Height, w = grid.Width;
        var features = new List<Feature>();
        void Capture(int block)
        {
            if (model.Outputs?.SingleOrDefault(level => level.Block == block) is not { } target) return;
            var map = target.Norm == null ? x : weights.Norm(x, target.Norm, 1e-5);
            features.Add(Feature.Of(map.view(h, w, -1).permute(2, 0, 1)));
        }
        Capture(0);
        int current = 0;
        for (int group = 0; group < grid.Depths.Length && current < grid.Depth; group++)
        {
            string path = grid.Groups + group;
            for (int i = 0; i < grid.Depths[group]; i++)
            {
                string layer = $"{path}.blocks.{i}.";
                Tensor Norm(Tensor state, string suffix) => weights.Norm(state, layer + "layernorm_" + suffix, config.LayerNormEps);
                var input = model.Continuous ? x : Norm(x, "before");
                var joined = WindowReference(weights, layer, grid, input, group, (i & 1) != 0, h, w);
                var residual = x + (model.Continuous ? Norm(joined, "before") : joined);
                var normalized = model.Continuous ? residual : Norm(residual, "after");
                var inner = Neural.Activate(weights.Linear(normalized, layer + names.Expand), config.HiddenAct);
                var result = weights.Linear(inner, layer + names.Contract);
                x = residual + (model.Continuous ? Norm(result, "after") : result);
                current++;
            }
            Capture(current);
            if (current == grid.Depth) break;

            var inputGrid = nn.functional.pad(x.view(h, w, -1), new long[] { 0, 0, 0, w % 2, 0, h % 2 });
            h = (h + 1) / 2;
            w = (w + 1) / 2;
            var rows = new List<long>();
            for (int y = 0; y < h; ++y)
            for (int col = 0; col < w; ++col)
            {
                int first = 4 * y * w + col * 2;
                rows.AddRange([first, first + 2 * w, first + 1, first + 2 * w + 1]);
            }
            var merged = inputGrid.flatten(0, 1).index_select(0, tensor(rows.ToArray())).reshape(1, h * w, -1);
            Tensor Reduce(Tensor value) => weights.Linear(value, path + ".downsample.reduction");
            Tensor Normalize(Tensor value) => weights.Norm(value, path + ".downsample.norm", 1e-5);
            x = model.Continuous ? Normalize(Reduce(merged)) : Reduce(Normalize(merged));
        }
        if (model.Outputs != null) return new(features.ToArray(), true);
        x = weights.Norm(x, grid.Root + "layernorm", config.LayerNormEps);
        if (model.Classes == 0) return new([Feature.Of(x.squeeze(0))], false);
        return Scores(weights.Linear(x.mean([1]), "classifier"), config.Labels);
    }

    private static Tensor WindowReference(ModelWeights weights, string path, WindowGeometry grid, Tensor x, int group,
        bool shifted, int h, int w)
    {
        using var scope = NewDisposeScope();
        var model = grid.Image!;
        var names = grid.Projections;
        int heads = grid.Heads[group];
        bool always = !model.Continuous && grid.Pyramid;
        int side = always ? grid.Window : Math.Min(grid.Window, Math.Min(h, w));
        int shift = shifted && (always || side < Math.Min(h, w)) ? side / 2 : 0;
        int paddedH = ((h + side - 1) / side) * side;
        int paddedW = ((w + side - 1) / side) * side;
        int length = side * side;
        int windows = paddedH * paddedW / length;
        var gather = new long[paddedH * paddedW];
        var restore = new long[h * w];
        var mask = new float[gather.Length * length];
        int n = 0;
        for (int y = 0; y < paddedH; y += side)
        for (int col = 0; col < paddedW; col += side)
        for (int i = 0; i < length; ++i)
        {
            int row = y + i / side + shift, channel = col + i % side + shift;
            int iy = row % paddedH, ix = channel % paddedW;
            gather[n] = iy * paddedW + ix;
            if (iy < h && ix < w) restore[iy * w + ix] = n;
            for (int j = 0; j < length; ++j)
            {
                bool splitY = (row >= paddedH) != (y + j / side + shift >= paddedH);
                bool splitX = (channel >= paddedW) != (col + j % side + shift >= paddedW);
                if (splitY || splitX) mask[n * length + j] = model.Continuous ? -200 : -100;
            }
            ++n;
        }

        var padded = nn.functional.pad(x.view(h, w, -1), new long[] { 0, 0, 0, paddedW - w, 0, paddedH - h });
        var values = padded.flatten(0, 1).index_select(0, tensor(gather)).view(windows, length, -1);
        Tensor Project(string name) => weights.Linear(values, path + name).view(windows, length, heads, -1).transpose(1, 2);
        var query = Project(names.Query);
        var key = Project(names.Key);
        string relative = path + names.Relative;
        var scores = model.Continuous ? Neural.Unit(query).matmul(Neural.Unit(key).transpose(2, 3)) *
            weights[relative + "logit_scale"].exp().clamp_max(100) :
            query.matmul(key.transpose(2, 3)) / Math.Sqrt(query.size(-1));
        var bias = WindowBiasReference(weights, relative, model, grid.Window, side, heads, group);
        scores = scores + bias + tensor(mask).view(windows, 1, length, length);
        var attended = scores.softmax(-1).matmul(Project(names.Value)).transpose(1, 2).reshape(windows * length, -1);
        return weights.Linear(attended.index_select(0, tensor(restore)), path + names.Output).unsqueeze(0)
            .MoveToOuterDisposeScope();
    }

    private static Tensor WindowBiasReference(ModelWeights weights, string root, WindowImage model, int window, int side,
        int heads, int group)
    {
        int length = side * side;
        var indices = new long[length * length];
        var xy = new float[indices.Length * 2];
        var scale = model.Pretrained?[group] ?? default;
        static float Encode(int offset, int units) =>
            Math.Sign(offset) * MathF.Log2(1 + 8f * Math.Abs(offset) / Math.Max(1, units - 1)) / 3;
        for (int i = 0; i < length; i++)
        for (int j = 0; j < length; j++)
        {
            int dy = i / side - j / side, dx = i % side - j % side;
            int position = i * length + j;
            indices[position] = (dy + window - 1) * (2 * window - 1) + dx + window - 1;
            xy[2 * position] = Encode(dy, scale.Height > 0 ? scale.Height : side);
            xy[2 * position + 1] = Encode(dx, scale.Width > 0 ? scale.Width : side);
        }
        var values = model.Continuous
            ? weights.Linear(weights.Linear(tensor(xy).view(-1, 2), root + "continuous_position_bias_mlp.0").relu(),
                root + "continuous_position_bias_mlp.2").sigmoid() * 16
            : weights[root + "relative_position_bias_table"].index_select(0, tensor(indices));
        return values.view(1, length, length, heads).permute(0, 3, 1, 2);
    }
}
