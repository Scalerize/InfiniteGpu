using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram Spectrogram(string root, long[] patch, int layers)
    {
        int width = (int)patch[0];
        var grid = new SpectrogramGeometry(Number("max_length", 1024), Number("num_mel_bins"));
        int rows = grid.Positions((int)patch[2], Number("frequency_stride", 10), Number("time_stride", 10));
        string stem = root + "embeddings.";
        if (!Shape(stem + "cls_token", 3).AsSpan().SequenceEqual([1L, 1, width]) ||
            !Shape(stem + "distillation_token", 3).AsSpan().SequenceEqual([1L, 1, width]) ||
            !Shape(stem + "position_embeddings", 3).AsSpan().SequenceEqual([1L, rows, width]))
            throw new NotSupportedException("The audio patch grid does not match the learned positions.");
        ImageBias(stem + "patch_embeddings.projection", width);
        string stack = root + "encoder.layer.";
        int expansion = (int)Shape(stack + "0.intermediate.dense.weight", 2)[0];
        Dimension("intermediate_size", expansion);
        for (int i = 0; i < layers; ++i) BindPatchLayer($"{stack}{i}.", width, expansion);
        ImageNorm(root + "layernorm", width);
        Resolved["spectrogram_prefix"] = root;
        if (!Has("classifier.dense.weight")) return Model("audio-spectrogram-transformer", "audio-feature-extraction");
        int classes = (int)Shape("classifier.dense.weight", 2)[0];
        ImageNorm("classifier.layernorm", width);
        ImageLinear("classifier.dense", classes, width);
        Dimension("num_labels", classes);
        return Model("audio-spectrogram-transformer", "audio-classification", "audio-feature-extraction");
    }
}
