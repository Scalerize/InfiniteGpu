using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class PatchVideoChecks
{
    // Full 3D convolution, scalar rotations and explicit all-to-all attention.
    private static float[] GridReference(StageContext stage, PatchVideoGeometry clip)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var config = Configuration.Read<VisionConfiguration>(stage.Model);
        var weights = stage.Weights;
        int heads = clip.Heads, width = clip.Width / heads;
        var grid = clip.Grid!;
        var film = VideoInput.Sample(stage, clip.NumFrames, clip.ImageSize).transpose(0, 1).unsqueeze(0);
        string kernel = clip.Root + "embeddings.patch_embeddings.proj";
        var features = nn.functional.conv3d(film, weights[kernel + ".weight"], weights.Optional(kernel + ".bias"),
            [clip.Depth, clip.PatchHeight, clip.PatchWidth]);
        var x = features.flatten(2).transpose(1, 2);

        Tensor Dense(Tensor input, string name) =>
            nn.functional.linear(input, weights[name + ".weight"], weights.Optional(name + ".bias"));
        Tensor Norm(Tensor input, string name) => weights.Norm(input, name, config.LayerNormEps);
        Tensor Mlp(Tensor input, string path) =>
            Dense(Neural.Activate(Dense(input, path + "mlp.fc1"), config.HiddenAct), path + "mlp.fc2");
        Tensor Attend(Tensor query, Tensor source, string path, bool axes)
        {
            Tensor Project(Tensor input, string role) =>
                Dense(input, path + role).view(-1, heads, width).transpose(0, 1).contiguous();
            var q = Project(query, axes ? "query" : "q_proj");
            var k = Project(source, axes ? "key" : "k_proj");
            var v = Project(source, axes ? "value" : "v_proj");
            if (axes)
            {
                Turn(q);
                Turn(k);
            }
            var scores = q.matmul(k.transpose(1, 2)) / Math.Sqrt(width);
            return scores.softmax(-1).matmul(v).transpose(0, 1).reshape(1, -1, clip.Width);
        }
        void Turn(Tensor input)
        {
            int side = clip.ImageSize / clip.PatchWidth;
            int pairs = width / 6;
            var values = MemoryMarshal.Cast<byte, float>(input.bytes);
            for (int h = 0; h < heads; ++h)
            for (int i = 0; i < clip.Tokens; ++i)
            for (int part = 0; part < 3; ++part)
            {
                int position = part switch
                {
                    0 => i / clip.Patches,
                    1 => i % clip.Patches / side,
                    _ => i % side
                };
                int start = (h * clip.Tokens + i) * width + part * 2 * pairs;
                for (int j = 0; j < pairs; ++j)
                {
                    int offset = start + 2 * j;
                    double a = position / Math.Pow(10000, 2 * j % pairs / (double)pairs);
                    double b = position / Math.Pow(10000, (2 * j + 1) % pairs / (double)pairs);
                    float left = values[offset], right = values[offset + 1];
                    values[offset] = (float)(left * Math.Cos(a) - right * Math.Sin(a));
                    values[offset + 1] = (float)(right * Math.Cos(b) + left * Math.Sin(b));
                }
            }
        }

        for (int i = 0; i < clip.Layers; ++i)
        {
            string path = $"{clip.Root}layer.{i}.";
            var before = Norm(x, path + "norm1");
            x += Dense(Attend(before, before, path + "attention.", true), path + "attention.proj");
            x += Mlp(Norm(x, path + "norm2"), path);
        }
        x = Norm(x, clip.Root + "layernorm");
        if (clip.Classes == 0) return Neural.Floats(x);
        for (int i = 0; i < grid.PoolLayers; ++i)
        {
            string path = $"pooler.self_attention_layers.{i}.";
            var before = Norm(x, path + "layer_norm1");
            x += Dense(Attend(before, before, path + "self_attn.", false), path + "self_attn.out_proj");
            x += Mlp(Norm(x, path + "layer_norm2"), path);
        }
        const string cross = "pooler.cross_attention_layer.";
        var query = weights["pooler.query_tokens"];
        var result = query + Attend(query, Norm(x, cross + "layer_norm1"), cross + "cross_attn.", false);
        result += Mlp(Norm(result, cross + "layer_norm2"), cross);
        return Neural.Floats(Dense(result, "classifier").softmax(-1));
    }
}
