using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

/// <summary>Dense reference for small checkpoints. Keep the entire padded grid, full channel
/// attention and all intermediate tensors to check the bounded worker passes independently.</summary>
internal static class DualAttentionReference
{
    internal static float[] Project(StageContext stage, DualAttentionGeometry model)
    {
        using var scope = NewDisposeScope();
        var w = stage.Weights;
        var state = new ImageProcessor(stage).Load(model.Width, targetHeight: model.Height).permute(0, 2, 3, 1);
        foreach (var layer in model.Layers)
        {
            if (layer.Reduction)
            {
                if (layer.PreNorm) state = w.Norm(state, layer.Prefix + "norm", 1e-5);
                state = Conv(state, layer.Projection, layer.Stride, layer.Padding, 1);
                if (!layer.PreNorm) state = w.Norm(state, layer.Prefix + "norm", 1e-5);
                continue;
            }
            state = state + Conv(state, layer.Convolution(1), 1, layer.Padding, layer.Channels);
            var input = w.Norm(state, layer.AttentionNorm, 1e-5);
            long h = state.size(1), width = state.size(2), c = layer.Channels;
            int window = model.Window;
            long rows = (h + window - 1) / window, columns = (width + window - 1) / window;
            if (layer.Channel) input = input.reshape(1, h * width, c);
            else
            {
                input = nn.functional.pad(input, new long[] { 0, 0, 0, columns * window - width, 0, rows * window - h });
                input = input.reshape(rows, window, columns, window, c).permute(0, 2, 1, 3, 4)
                    .reshape(rows * columns, window * window, c);
            }
            var packed = w.Linear(input, layer.AttentionPath + "qkv")
                .reshape(input.size(0), input.size(1), 3, layer.Groups, c / layer.Groups)
                .permute(2, 0, 3, 1, 4);
            if (layer.Channel) packed = packed.transpose(-1, -2);
            var scores = packed[0].matmul(packed[1].transpose(-1, -2)) / Math.Sqrt(packed.size(-1));
            var output = scores.softmax(-1).matmul(packed[2]);
            if (layer.Channel) output = output.transpose(-1, -2);
            output = w.Linear(output.transpose(1, 2).reshape(input.shape), layer.AttentionPath + "proj");
            if (!layer.Channel) output = output.reshape(rows, columns, window, window, c).permute(0, 2, 1, 3, 4)
                .reshape(1, rows * window, columns * window, c).narrow(1, 0, h).narrow(2, 0, width);
            state = state + output.reshape(state.shape);
            state = state + Conv(state, layer.Convolution(2), 1, layer.Padding, layer.Channels);
            var expanded = w.Linear(w.Norm(state, layer.FeedForwardNorm, 1e-5), layer.FeedForward + "fc1");
            state = state + w.Linear(expanded.gelu(), layer.FeedForward + "fc2");
        }
        var x = w[model.Position + "column_embeddings.weight"].narrow(0, 0, 4).unsqueeze(0).repeat(3, 1, 1);
        var y = w[model.Position + "row_embeddings.weight"].narrow(0, 0, 3).unsqueeze(1).repeat(1, 4, 1);
        var position = cat([x, y], -1);
        var time = w.Optional(model.Projector + "visual_temporal_embed.pos_idx_to_embed")?[0] ??
            tensor(new float[] { 0, 1, 0, 1, 0, 1, 0, 1 });
        var features = (state + position + time).reshape(1, 12, 8);
        var tokens = cat([features.mean([1], keepdim: true), features], 1);
        var matrix = model.LinearProjection ? w[model.Projector + "image_projection.weight"].transpose(0, 1) :
            w[model.Projector + "image_projection"];
        return Neural.Floats(w.Norm(tokens.matmul(matrix), model.Projector + "image_proj_norm", 1e-5));

        Tensor Conv(Tensor input, string name, int stride, int padding, int groups) =>
            nn.functional.conv2d(input.permute(0, 3, 1, 2).contiguous(), w[name + ".weight"], w[name + ".bias"],
                [stride, stride], [padding, padding], groups: groups).permute(0, 2, 3, 1);
    }
}
