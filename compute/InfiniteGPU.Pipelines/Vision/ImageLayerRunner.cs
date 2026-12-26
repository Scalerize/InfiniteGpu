using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed class ImageLayerRunner(StageContext stage, ImageLayerRunner.Config config)
{
    internal sealed record Config(ImageLayers ImageLayers,
        [property: JsonPropertyName("id2label")] Dictionary<int, string>? Labels = null);

    internal PipelineReply Run()
    {
        using var scope = NewDisposeScope();
        var graph = config.ImageLayers;
        var shape = graph.Input;
        if (!stage.First || !stage.Last || shape.Width > stage.Limits.MaxImageSide ||
            shape.Height > stage.Limits.MaxImageSide || (long)shape.Width * shape.Height > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid layer input.");
        var pixels = new ImageProcessor(stage).Load(shape.Width, targetHeight: shape.Height);
        var output = Evaluate(stage.Weights, pixels, graph, stage.Cancellation);
        if (stage.Task == "image-feature-extraction")
            return FeatureMatrixOutput.Write(stage, output.ndim == 2 ? output :
                output.permute(0, 2, 3, 1).reshape(-1, output.size(1)));
        var last = graph.Layers[^1];
        if (!last.Output.Vector) throw new InvalidDataException("A classification head must output a vector.");
        if (last.Operation != ImageOperation.Softmax && last.Activation is "linear" or "identity")
            output = output.softmax(1);
        return Classification.Top(Neural.Floats(output), config.Labels);
    }

    internal static Tensor Evaluate(ModelWeights weights, Tensor input, ImageLayers graph, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        Check(input, graph.Input);
        weights.UseFilters(PipelineFamily.Whole, graph);
        int[] last = graph.LastUses();
        var values = new Tensor[graph.Layers.Length + 1];
        values[0] = input.alias();
        for (int i = 0; i < graph.Layers.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            var layer = graph.Layers[i];
            var x = values[i];
            var result = layer.Operation switch
            {
                ImageOperation.Convolution => ImageConvolution.Apply(weights, x, layer),
                ImageOperation.MaxPool => F.max_pool2d(x, layer.Size.Values(), layer.Stride.Values(),
                    layer.Padding.Values(), layer.Dilation.Values()),
                ImageOperation.AveragePool => F.avg_pool2d(x, layer.Size.Values(), layer.Stride.Values(),
                    layer.Padding.Values(), count_include_pad: layer.IncludePad),
                ImageOperation.GlobalAveragePool => x.mean([2, 3], keepdim: !layer.Output.Vector),
                ImageOperation.GlobalMaxPool => x.amax([2, 3], keepdim: !layer.Output.Vector),
                ImageOperation.Flatten => x.flatten(1),
                ImageOperation.Linear => weights.Linear(x, layer.Module),
                ImageOperation.LayerNorm or ImageOperation.RmsNorm =>
                    weights.Normalize(x, layer.Module, layer.Operation == ImageOperation.RmsNorm, layer.Epsilon),
                ImageOperation.BatchNorm => ImageConvolution.Normalize(weights, x, layer.Module, layer.Epsilon),
                ImageOperation.Add => x + values[layer.Source],
                ImageOperation.Multiply => x * values[layer.Source],
                ImageOperation.Concatenate => cat([x, values[layer.Source]], 1),
                ImageOperation.Activation => x.alias(),
                ImageOperation.Softmax => x.softmax(1),
                _ => throw new InvalidDataException("Unrecognized layer operation.")
            };
            var activated = layer.Activation == "softmax" ? result.softmax(1) : Neural.Activate(result, layer.Activation);
            Check(activated, layer.Output);
            values[i + 1] = activated.MoveToOuterDisposeScope();
            if (last[i] == i) x.Dispose();
            if (layer.Source >= 0 && layer.Source < i && last[layer.Source] == i) values[layer.Source].Dispose();
        }
        return values[^1].MoveToOuterDisposeScope();
    }

    private static void Check(Tensor value, ImageDimensions shape)
    {
        if (value.ndim != (shape.Vector ? 2 : 4) || value.size(0) != 1 || value.size(1) != shape.Channels ||
            !shape.Vector && (value.size(2) != shape.Height || value.size(3) != shape.Width))
            throw new InvalidDataException("Unexpected layer output shape.");
    }
}
