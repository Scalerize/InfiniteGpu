using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Text-only execution shares the causal grouped-query tower between
/// prompt formats. A subscriber can retain specific layers before they are released.</summary>
internal sealed class CausalTextTower(StageContext stage, CausalPromptSettings config, ModelWeights text)
{
    internal Tensor Run(Tensor input, int layers, Action<int, Tensor>? capture = null)
    {
        int start = Math.Max(0, stage.Start - 1), end = Math.Min(layers, stage.End - 1);
        var hidden = input.squeeze(0);
        if (start >= end) return hidden;
        int length = checked((int)hidden.size(0));
        var rotation = new RotaryTable(RotaryTable.Frequencies(config.Shape), hidden, 0, length);
        for (int i = start; i < end; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            string root = $"layers.{i}.";
            using var layer = text.Section("text_encoder." + root);
            using var previous = hidden;
            hidden = Transform(previous, layer, root, rotation, length);
            capture?.Invoke(i + 1, hidden);
        }
        return hidden;
    }

    private Tensor Transform(Tensor input, ModelWeights layer, string root, RotaryTable rotation, int length)
    {
        using var scope = NewDisposeScope();
        var shape = config.Shape;
        string attention = root + "self_attn.";
        var normalized = layer.Normalize(input, root + "input_layernorm", true, shape.Epsilon);
        var (q, k, v) = layer.Triple(normalized, attention + "q_proj", attention + "k_proj", attention + "v_proj");
        Tensor Split(Tensor x) => x.view(length, -1, shape.HeadWidth).transpose(0, 1);
        Tensor Head(Tensor x, string projection)
        {
            var heads = Split(x);
            return config.ModelType == "qwen3_vl_text"
                ? layer.Normalize(heads, attention + projection + "_norm", true, shape.Epsilon)
                : heads;
        }
        var attended = DecoderBlock.Grouped(rotation.Rotate(Head(q, "q")), rotation.Rotate(Head(k, "k")), Split(v),
            rotation, shape, null, 0, length, stage.Cancellation);
        var residual = layer.Linear(attended, attention + "o_proj").add_(input);
        var feed = layer.Normalize(residual, root + "post_attention_layernorm", true, shape.Epsilon);
        return layer.Gated(feed, root + "mlp.", config.HiddenAct).add_(residual).MoveToOuterDisposeScope();
    }
}
