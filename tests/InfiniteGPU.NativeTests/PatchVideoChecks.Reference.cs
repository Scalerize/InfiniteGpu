using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class PatchVideoChecks
{
    // Full clip, full spatial batch and explicit attention scores. This reference never
    // calls the tiled projection, streaming patchifier or divided-attention implementation.
    private static float[] Reference(StageContext stage, PatchVideoGeometry clip)
    {
        using var inference = inference_mode();
        using var scope = NewDisposeScope();
        var config = Configuration.Read<VisionConfiguration>(stage.Model);
        var weights = stage.Weights;
        int frames = clip.NumFrames, patches = clip.Patches, width = clip.Width;
        var pixels = VideoInput.Sample(stage, frames, clip.ImageSize);
        string stem = clip.Root + "embeddings.";
        var cls = weights.Optional(stem + "cls_token");
        var position = weights.Optional(stem + "position_embeddings");
        var kernel = weights[stem + "patch_embeddings.projection.weight"];
        var bias = weights.Optional(stem + "patch_embeddings.projection.bias");
        Tensor state;
        if (clip.Attention == PatchVideoAttention.Tubelets)
        {
            var volume = nn.functional.conv3d(pixels.transpose(0, 1).unsqueeze(0), kernel, bias,
                [clip.Depth, clip.PatchHeight, clip.PatchWidth]);
            var tokens = volume.flatten(2).transpose(1, 2);
            if (!clip.Sinusoidal) state = cat([cls!, tokens], 1) + position!;
            else
            {
                float[] angles = new float[clip.Tokens * width];
                for (int time = 0; time < clip.Tokens; time++)
                for (int i = 0; i < width; i++)
                {
                    double radians = time / Math.Pow(10000, 2d * (i / 2) / width);
                    angles[time * width + i] = (float)(i % 2 == 0 ? Math.Sin(radians) : Math.Cos(radians));
                }
                state = tokens + tensor(angles).view(1, clip.Tokens, width);
            }
        }
        else
        {
            var embeddings = nn.functional.conv2d(pixels, kernel, bias, [clip.PatchHeight, clip.PatchWidth]);
            var all = cat([cls!.expand(frames, 1, width), embeddings.flatten(2).transpose(1, 2)], 1) + position!;
            if (clip.Independent) state = all;
            else
            {
                var grid = all.narrow(1, 1, patches).transpose(0, 1) + weights[stem + "time_embeddings"];
                state = cat([all.narrow(0, 0, 1).narrow(1, 0, 1), grid.reshape(1, -1, width)], 1);
            }
        }

        for (int i = 0; i < clip.Layers; ++i)
        {
            string layer = $"{clip.Root}encoder.layer.{i}.";
            if (clip.Attention == PatchVideoAttention.Divided)
            {
                var temporal = state.narrow(1, 1, clip.Tokens - 1).reshape(patches, frames, width);
                var time = Attention(Norm(temporal, layer + "temporal_layernorm"), layer + "temporal_attention.");
                var spatial = (temporal + Dense(time, layer + "temporal_dense")).transpose(0, 1);
                var original = state.narrow(1, 0, 1);
                var batch = cat([original.expand(frames, 1, width), spatial], 1);
                var delta = Attention(Norm(batch, layer + "layernorm_before"), layer + "attention.");
                var summary = original + delta.narrow(1, 0, 1).mean([0], keepdim: true);
                var grid = spatial + delta.narrow(1, 1, patches);
                state = cat([summary, grid.transpose(0, 1).reshape(1, -1, width)], 1);
            }
            else state += Attention(Norm(state, layer + "layernorm_before"), layer + "attention.");
            var mlp = Dense(Norm(state, layer + "layernorm_after"), layer + "intermediate.dense");
            state += Dense(Neural.Activate(mlp, config.HiddenAct), layer + "output.dense");
        }
        if (weights.Has(clip.Root + "layernorm.weight")) state = Norm(state, clip.Root + "layernorm");
        if (clip.Classes > 0)
        {
            var pooled = weights.Has("fc_norm.weight") ? Norm(state.mean([1]), "fc_norm") : state.select(1, 0);
            state = Dense(pooled, "classifier").softmax(-1);
        }
        return Neural.Floats(state);

        Tensor Dense(Tensor input, string name)
        {
            var x = input.matmul(weights[name + ".weight"].T);
            return weights.Optional(name + ".bias") is { } b ? x + b : x;
        }

        Tensor Norm(Tensor input, string name) =>
            nn.functional.layer_norm(input, [width], weights[name + ".weight"], weights.Optional(name + ".bias"), config.LayerNormEps);

        Tensor Attention(Tensor input, string name)
        {
            string group = name + "attention.";
            var qkv = weights.Has(group + "qkv.weight") ? Dense(input, group + "qkv").chunk(3, -1)
                : [Dense(input, group + "query"), Dense(input, group + "key"), Dense(input, group + "value")];
            if (weights.Optional(group + "q_bias") is { } queryBias) qkv[0].add_(queryBias);
            if (weights.Optional(group + "v_bias") is { } valueBias) qkv[2].add_(valueBias);
            int head = width / clip.Heads;
            Tensor Split(Tensor x) => x.reshape(x.size(0), x.size(1), clip.Heads, head).transpose(1, 2);
            var attention = (Split(qkv[0]).matmul(Split(qkv[1]).transpose(2, 3)) / Math.Sqrt(head)).softmax(-1);
            var value = attention.matmul(Split(qkv[2])).transpose(1, 2).reshape(input.shape);
            return Dense(value, name + "output.dense");
        }
    }
}
