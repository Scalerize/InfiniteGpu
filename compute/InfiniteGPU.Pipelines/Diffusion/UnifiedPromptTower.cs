using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Residual-normalized prompt layers reuse grouped causal attention and
/// matrix readers. A consumer reads its producer's rotated keys and unit-RMS
/// values, including when a worker boundary bisects that sharing interval.</summary>
internal static class UnifiedPromptTower
{
    internal static void Transform(StageContext stage, UnifiedPrompt tower, Tensor previous, int start, int end,
        Tensor history)
    {
        using var scope = NewDisposeScope();
        int length = checked((int)previous.size(1)), width = tower.HiddenSize;
        var shared = new Dictionary<int, (Tensor K, Tensor V)>();
        long read = (start + 1L) * width;
        foreach (var layer in tower.Live(start))
        {
            Tensor Load()
            {
                int fields = checked(layer.KeyHeads * layer.HeadWidth);
                var state = previous.narrow(2, read, fields).view(length, layer.KeyHeads, layer.HeadWidth);
                read += fields;
                return state.transpose(0, 1);
            }
            shared.Add(layer.Source, (Load(), Load()));
        }
        var hidden = previous.narrow(2, (long)start * width, width).squeeze(0).contiguous();
        for (int i = start; i < end; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            using var input = hidden;
            var layer = tower.Layers[i];
            int head = layer.HeadWidth;
            string root = $"text_encoder.layers.{i}.", path = root + "self_attn.";
            using var weights = stage.Weights.Section(root);
            var shape = new TransformerShape(tower.Layers.Length, width, layer.Expansion, tower.Heads,
                layer.KeyHeads, head, 0, length, true, false, layer.Theta, tower.Epsilon);
            var frequencies = RotaryTable.Frequencies(shape);
            for (int j = 0; j < frequencies.Length; j++)
                frequencies[j] = j < layer.Pairs ? (float)(frequencies[j] / layer.Factor) : 0;
            var rotation = new RotaryTable(frequencies, input, 0, length, window: layer.Sliding ? tower.Window : 0,
                cachedPrefix: 0);
            Tensor Norm(Tensor tensor, string name) => weights.Normalize(tensor, root + name + "_layernorm", true, tower.Epsilon);
            var state = Norm(input, "input");
            Tensor Heads(string name) => weights.Linear(state, path + name + "_proj")
                .view(length, -1, head).transpose(0, 1);
            Tensor Rotate(Tensor x, string name) => rotation.Rotate(
                weights.Normalize(x, path + name + "_norm", true, tower.Epsilon));
            // SDPA divides by sqrt(head width). This tower uses unscaled logits.
            var query = Rotate(Heads("q"), "q").mul_(Math.Sqrt(head));
            Tensor keys, values;
            if (layer.Source != i) (keys, values) = shared[layer.Source];
            else
            {
                var raw = Heads("k");
                keys = Rotate(raw, "k");
                values = DecoderBlock.Normalize(layer.KeyEqualsValue ? raw : Heads("v"), null, tower.Epsilon);
                if (layer.LastConsumer > i)
                    shared.Add(i, (keys.MoveToOuterDisposeScope(), values.MoveToOuterDisposeScope()));
            }
            var attended = DecoderBlock.Grouped(query, keys, values, rotation, shape, null, 0, length, stage.Cancellation);
            var residual = Norm(weights.Linear(attended, path + "o_proj"), "post_attention").add_(input);
            var feed = weights.Gated(Norm(residual, "pre_feedforward"), root + "mlp.", "gelu_pytorch_tanh");
            var result = Norm(feed, "post_feedforward").add_(residual).mul_(weights[root + "layer_scalar"]);
            if (i + 1 == tower.Layers.Length)
                result = stage.Weights.Normalize(result, "text_encoder.norm", true, tower.Epsilon);
            history.narrow(2, (i + 1L) * width, width).copy_(result.unsqueeze(0));
            hidden = result.MoveToOuterDisposeScope();
        }
        long write = (end + 1L) * width;
        foreach (var layer in tower.Live(end))
        {
            var (key, value) = shared[layer.Source];
            void Save(Tensor tensor)
            {
                int fields = checked(layer.KeyHeads * layer.HeadWidth);
                history.narrow(2, write, fields).view(length, layer.KeyHeads, layer.HeadWidth)
                    .copy_(tensor.transpose(0, 1));
                write += fields;
            }
            Save(key);
            Save(value);
        }
    }
}
