using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private HybridGeometry BindHybrid(JsonElement config, string prefix, int windowOverride = 0) =>
        BindHybridShape(HybridGeometry.Read(config, windowOverride), prefix);

    private HybridGeometry BindHybridShape(HybridGeometry shape, string prefix)
    {
        shape = WeightLayout.ResolveHybridOperators(shape, prefix, Has);
        Vector(prefix + "embedding_norm.weight", shape.Width);
        if (Count(prefix + "layers.", ".operator_norm.weight") != shape.Layers)
            throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i < shape.Layers; ++i)
        {
            foreach (var t in WeightLayout.HybridBlock(shape, prefix + $"layers.{i}.", i))
                if (!Shape(t.Name, t.Dimensions.Length).AsSpan().SequenceEqual(t.Dimensions))
                    throw new NotSupportedException(TensorProgram.Incomplete);
        }
        return shape;
    }

    private HybridGeometry BindHybridAudio(JsonElement encoder, string prefix, int outputWidth)
    {
        int filters = encoder.GetProperty("num_mel_bins").GetInt32(), channels = encoder.GetProperty("conv_channels").GetInt32();
        int window = encoder.GetProperty("sliding_window").GetInt32();
        var model = BindHybrid(encoder.GetProperty("text_config"), prefix + "audio_encoder.lfm.", window);
        if (filters < 1 || filters % 8 != 0 || channels < 1 || window < 1 ||
            encoder.GetProperty("hidden_size").GetInt32() != model.Width)
            throw new NotSupportedException(TensorProgram.Incomplete);
        string stem = prefix + "audio_encoder.downsample.";
        foreach (string op in new[] { "conv_in", "conv_mid", "conv_end", "lin_mid", "lin_end" })
        {
            bool spatial = op.StartsWith("conv_", StringComparison.Ordinal);
            int kernel = spatial ? 3 : 1;
            Kernel(stem + op + ".weight", channels, spatial ? 1 : channels, kernel, kernel);
            Vector(stem + op + ".bias", channels);
        }
        if (!Shape(stem + "lin_out.weight", 3).AsSpan().SequenceEqual([model.Width, (long)channels * filters / 8, 1]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        Vector(stem + "lin_out.bias", model.Width);
        string head = prefix + "audio_projector.";
        Vector(head + "layer_norm.weight", model.Width);
        Vector(head + "layer_norm.bias", model.Width);
        Matrix(head + "linear_1.weight", outputWidth, model.Width);
        Matrix(head + "linear_2.weight", outputWidth, outputWidth);
        Vector(head + "linear_1.bias", outputWidth);
        Vector(head + "linear_2.bias", outputWidth);
        return model;
    }
}
