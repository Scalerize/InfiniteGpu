using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Formats.HuggingFace;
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
            var common = ImageOperations.Normalize(layer,
                layer.Operation == ImageOperation.Linear ? weights.Has(layer.Module + ".bias") : null);
            var result = common switch
            {
                Convolution filter => ImageConvolution.Apply(weights, x, layer, filter),
                Gemm { TransposeLeft: false, TransposeRight: true, Alpha: 1, Beta: 1 } dense =>
                    weights.Project(x, layer.Module, dense.HasBias ? weights[layer.Module + ".bias"] : null),
                Normalization { Kind: OperationKind.BatchNormalization } norm =>
                    ImageConvolution.Normalize(weights, x, layer.Module, norm.Epsilon),
                Normalization { Axis: -1 } norm =>
                    weights.Normalize(x, layer.Module, norm.Kind == OperationKind.RMSNormalization, norm.Epsilon),
                Pooling pool => Pool(x, pool),
                Gelu gelu => Neural.Activate(x, gelu.Approximate ? "gelu_new" : "gelu"),
                Swish swish => swish.Alpha == 1 ? F.silu(x) : x * (x * swish.Alpha).sigmoid(),
                ActivationOperation { Kind: OperationKind.Mish } => Neural.Activate(x, "mish"),
                AxisOperation { Kind: OperationKind.Flatten } op => x.flatten(op.Axis),
                AxisOperation { Kind: OperationKind.Concat } op => cat([x, values[layer.Source]], op.Axis),
                AxisOperation { Kind: OperationKind.Softmax } op => x.softmax(op.Axis),
                Reduction { Kind: OperationKind.ReduceMean } op => x.mean(op.Axes.ToArray(), keepdim: op.KeepDimensions),
                Reduction { Kind: OperationKind.ReduceMax } op => x.amax(op.Axes.ToArray(), keepdim: op.KeepDimensions),
                TensorOperation { Kind: OperationKind.Add } => x + values[layer.Source],
                TensorOperation { Kind: OperationKind.Mul } => x * values[layer.Source],
                TensorOperation { Kind: OperationKind.Relu } => x.relu(),
                TensorOperation { Kind: OperationKind.Sigmoid } => x.sigmoid(),
                TensorOperation { Kind: OperationKind.Tanh } => x.tanh(),
                TensorOperation { Kind: OperationKind.Identity } => x.alias(),
                null => Native(weights, x, layer),
                _ => throw new InvalidDataException("Unrecognized layer operation.")
            };
            // An activation layer already produced its result. Other layers may have a fused activation.
            var activated = common != null && layer.Operation == ImageOperation.Activation ? result :
                layer.Activation == "softmax" ? result.softmax(1) : Neural.Activate(result, layer.Activation);
            Check(activated, layer.Output);
            values[i + 1] = activated.MoveToOuterDisposeScope();
            if (last[i] == i) x.Dispose();
            if (layer.Source >= 0 && layer.Source < i && last[layer.Source] == i) values[layer.Source].Dispose();
        }
        return values[^1].MoveToOuterDisposeScope();
    }

    private static Tensor Pool(Tensor x, Pooling pool)
    {
        if (pool.Axes.Length != 2 || pool.Axes.Any(axis => axis.Before != axis.After))
            throw new NotSupportedException("The native image pool requires symmetric two-dimensional padding.");
        long[] kernel = pool.Axes.Select(a => a.Kernel).ToArray();
        long[] strides = pool.Axes.Select(a => a.Stride).ToArray();
        long[] padding = pool.Axes.Select(a => a.Before).ToArray();
        if (pool.Kind == OperationKind.MaxPool)
            return F.max_pool2d(x, kernel, strides, padding, pool.Axes.Select(a => a.Dilation).ToArray());
        if (pool.Axes.Any(a => a.Dilation != 1))
            throw new NotSupportedException("A dilated average pool requires a compatible backend.");
        return F.avg_pool2d(x, kernel, strides, padding, count_include_pad: pool.IncludePad);
    }

    private static Tensor Native(ModelWeights weights, Tensor x, ImageLayer layer) => layer.Operation switch
    {
        ImageOperation.LayerNorm or ImageOperation.RmsNorm =>
            weights.Normalize(x, layer.Module, layer.Operation == ImageOperation.RmsNorm, layer.Epsilon),
        ImageOperation.BatchNorm => ImageConvolution.Normalize(weights, x, layer.Module, layer.Epsilon),
        ImageOperation.Activation => x.alias(),
        _ => throw new InvalidDataException("Unrecognized layer operation.")
    };

    private static void Check(Tensor value, ImageDimensions shape)
    {
        if (value.ndim != (shape.Vector ? 2 : 4) || value.size(0) != 1 || value.size(1) != shape.Channels ||
            !shape.Vector && (value.size(2) != shape.Height || value.size(3) != shape.Width))
            throw new InvalidDataException("Unexpected layer output shape.");
    }
}
