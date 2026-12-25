using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record DepthwiseImageConfiguration(DepthwiseImageGeometry DepthwiseImage, string HiddenAct = "gelu",
    double LayerNormEps = 1e-12, [property: JsonPropertyName("id2label")] Dictionary<int, string>? Labels = null,
    ImageSettings? ImageSettings = null);

/// <summary>Retain channels-last feature maps between successive convolutions. Each worker
/// receives only its own residual units, the working state and any earlier levels explicitly
/// requested by a backbone export.</summary>
internal sealed partial class DepthwiseImageEncoder(StageContext stage, DepthwiseImageConfiguration config)
{
    private readonly ModelWeights _weights = stage.Weights;
    private double SpatialEpsilon => config.DepthwiseImage.Integrated ? config.LayerNormEps : 1e-6;

    internal PipelineReply Run()
    {
        using var scope = NewDisposeScope();
        var processor = config.ImageSettings ?? Configuration.ReadOrDefault<ImageSettings>(stage.Model, "preprocessor_config.json");
        var model = config.DepthwiseImage;
        int target = processor.Dimension("shortest_edge", processor.Dimension("width", model.Width));
        model = model with { Width = target, Height = processor.Dimension("height", processor.Dimension("shortest_edge", model.Height)) };
        model.Validate();
        stage.OutputBlock(model.Blocks, model.Layers.Length + (model.PooledNorm == null ? 1 : 2));
        if (model.Width > stage.Limits.MaxImageSide ||
            model.Height > stage.Limits.MaxImageSide || (long)model.Width * model.Height > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid depthwise image stage.");
        int[] outputs = model.OutputBlocks ?? [];
        var retained = new List<Tensor>(outputs.Length);
        Tensor state;
        if (stage.First)
        {
            using var batch = NewDisposeScope();
            bool crop = processor.CenterCrop ?? (processor.CropPct is > 0 and < 1 && target < 384);
            var input = new ImageProcessor(stage, processor with { DoCenterCrop = crop }).Load(target, targetHeight: model.Height);
            if (input.size(2) != model.Height || input.size(3) != model.Width)
                throw new InvalidDataException("Unexpected processed image size.");
            if (outputs is [-1, ..]) retained.Add(input.permute(0, 2, 3, 1).contiguous().MoveToOuterDisposeScope());
            var projected = Convolve(input, model.Prefix + model.Kernels.Stem, model.Patch);
            state = _weights.Norm(projected, model.Prefix + model.Kernels.StemNorm, SpatialEpsilon).MoveToOuterDisposeScope();
        }
        else
        {
            state = Resume(model, outputs, retained);
        }
        Validate(state, model.After(Math.Max(0, stage.Start - 1)));

        for (int block = Math.Max(1, stage.Start); block < Math.Min(stage.End, model.Layers.Length + 1); ++block)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var layer = model.Layers[block - 1];
            if (retained.Count < outputs.Length && outputs[retained.Count] == block - 1)
                retained.Add(Capture(model, state, retained.Count, layer.Reduction));
            if (layer.Reduction)
            {
                using var batch = NewDisposeScope();
                var input = _weights.Norm(state, layer.Prefix + "0", SpatialEpsilon);
                state.Dispose();
                state = Convolve(input.permute(0, 3, 1, 2), layer.Prefix + "1", layer.Kernel)
                    .contiguous().MoveToOuterDisposeScope();
            }
            else Residual(state, layer);
        }

        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            output.Write([state, .. retained]);
            return new(Format: "igpa");
        }
        if (stage.Task == "image-feature-extraction") return Features(model, state, retained);
        var logits = Logits(state);
        return Classification.Top(Neural.Floats(logits.softmax(-1)), config.Labels);
    }

    internal Tensor Logits(Tensor state)
    {
        using var scope = NewDisposeScope();
        var pooled = state.mean([1, 2]);
        var norm = config.DepthwiseImage.PooledNorm ?? config.DepthwiseImage.Prefix + "layernorm";
        if (_weights.Has(norm + ".weight")) pooled = _weights.Norm(pooled, norm, config.LayerNormEps);
        return _weights.Linear(pooled, "classifier").MoveToOuterDisposeScope();
    }

    private Tensor Convolve(Tensor x, string root, int stride, int padding = 0, int groups = 1)
    {
        return nn.functional.conv2d(x, _weights[root + ".weight"], _weights.Optional(root + ".bias"),
            [stride, stride], [padding, padding], groups: groups).permute(0, 2, 3, 1);
    }

    private void Residual(Tensor state, DepthwiseImageLayer layer)
    {
        using var scope = NewDisposeScope();
        string path = layer.Prefix;
        var roles = config.DepthwiseImage.Kernels;
        var convolution = Convolve(state.permute(0, 3, 1, 2), path + roles.Depthwise, 1, layer.Kernel / 2, layer.Channels);
        var normalized = _weights.Norm(convolution, path + roles.LayerNorm, SpatialEpsilon).view(-1, layer.Channels);
        var destination = state.view(-1, layer.Channels);
        var scale = _weights.Optional(path + roles.Scale);
        int rows = checked((int)destination.size(0));
        int step = Math.Min(stage.Limits.PrefillChunkTokens, rows);
        Tensor? expanded = null;
        Tensor? response = null;
        Tensor? bias = null;
        if (layer.ResponseNorm)
        {
            // Keep at most one expanded tile. A map that fits in one tile needs no second projection.
            var energy = zeros([layer.Expansion], ScalarType.Float32);
            for (int first = 0; first < rows; first += step)
            {
                using var tile = NewDisposeScope();
                var values = Project(first, Math.Min(step, rows - first));
                energy.add_(values.square().sum(0L));
                if (rows == step) expanded = values.MoveToOuterDisposeScope();
            }
            energy.sqrt_();
            response = energy.div_(energy.mean().add_(SpatialEpsilon)).mul_(_weights[path + "grn.weight"].flatten()).add_(1);
            bias = _weights[path + "grn.bias"].flatten();
        }
        for (int first = 0; first < rows; first += step)
        {
            using var tile = NewDisposeScope();
            int count = Math.Min(step, rows - first);
            var values = expanded ?? Project(first, count);
            if (response is not null) values.mul_(response).add_(bias!);
            var branch = _weights.Linear(values, path + roles.Project);
            if (scale is not null) branch.mul_(scale);
            destination.narrow(0, first, count).add_(branch);
        }

        Tensor Project(int first, int count)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            return Neural.Activate(_weights.Linear(normalized.narrow(0, first, count), path + roles.Expand), config.HiddenAct);
        }
    }
}
