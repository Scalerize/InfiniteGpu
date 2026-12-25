using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private CheckpointBinding? BindImageWeights()
    {
        bool embedded = _config.TryGetProperty("pretrained_cfg", out var metadata);
        if (!embedded && !_config.TryGetProperty("num_block_repeats", out _) &&
            !_config.TryGetProperty("first_layer_is_expansion", out _)) return null;
        if (ImageWeights.Identify(_tensors.Values) is not { } layout) return null;
        if (layout is ImageWeightLayout.Inverted or ImageWeightLayout.Expanded)
        {
            var weights = ImageWeights.Canonical(layout, _tensors.Values.ToArray());
            var native = Bind(_config, weights);
            if (native.Network.Mobile == null) throw new NotSupportedException(TensorProgram.Incomplete);
            return native with { Network = native.Network with { ImageLayout = layout } };
        }
        if (!embedded || metadata.ValueKind != JsonValueKind.Object)
            throw new NotSupportedException(TensorProgram.Missing);
        var settings = metadata.Deserialize<TimmPreprocessing>(TimmPreprocessing.Options)!;
        settings.Validate();
        int height = settings.InputSize![1], width = settings.InputSize[2];
        string pooling = layout == ImageWeightLayout.Patch ? "token" : "avg";
        if (_config.TryGetProperty("global_pool", out var pool) &&
            (pool.ValueKind != JsonValueKind.String || pool.GetString() != pooling))
            throw new NotSupportedException("Unexpected pooling operator for this image tower.");

        var mapped = ImageWeights.Canonical(layout, _tensors.Values.ToArray());
        var document = Resolved;
        document["image_size"] = height == width ? JsonValue.Create(height) : new JsonArray(height, width);
        document["image_settings"] = JsonSerializer.SerializeToNode(new
        {
            image_mean = settings.Mean, image_std = settings.Std, resample = settings.Filter,
            crop_pct = settings.CropPct, do_center_crop = settings.CropMode != "squash", resize_short_edge = true
        });
        if (layout != ImageWeightLayout.Mobile) document["hidden_act"] = layout == ImageWeightLayout.Residual ? "relu" : "gelu";
        document["layer_norm_eps"] = layout == ImageWeightLayout.Window ? 1e-5 : 1e-6;
        if (layout == ImageWeightLayout.Patch)
            document["num_attention_heads"] = TimmAttention.Heads(_config, mapped);
        if (layout == ImageWeightLayout.Window) TimmWindows.Apply(_config, document, mapped);
        var binding = Bind(JsonSerializer.SerializeToElement(document), mapped);
        var model = binding.Network;
        int classes = model.ResidualImage?.Classes ?? model.DepthwiseImage?.Classes ??
            model.PatchImage?.Classes ?? model.Windows?.Image?.Classes ?? model.Mobile?.Mask?.Labels ?? model.Mobile?.Classes ??
            throw new NotSupportedException(TensorProgram.Incomplete);
        if (_config.TryGetProperty("num_classes", out var labels)
            ? labels.ValueKind != JsonValueKind.Number || !labels.TryGetInt32(out int count) || count != classes
            : settings.NumClasses != null && settings.NumClasses != classes)
            throw new NotSupportedException("The number of image labels disagrees with the classifier.");
        return binding with { Network = model with { ImageLayout = layout } };
    }
}
