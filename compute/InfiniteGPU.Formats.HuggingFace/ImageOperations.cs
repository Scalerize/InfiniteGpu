using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Formats.HuggingFace;

/// <summary>Use the inspected layer, never a repository name, to select the operation.</summary>
public static class ImageOperations
{
    public static Convolution Convolution(ImageLayer layer)
    {
        if (layer.Operation != ImageOperation.Convolution || layer.Kernel is not { } kernel)
            throw new InvalidDataException("Expected a bound image convolution.");
        return new(2, layer.Groups, kernel.Bias, layer.Stride.Values(), layer.Padding.Values(), layer.Dilation.Values());
    }

    public static PortableOperation? Normalize(ImageLayer layer, bool? hasBias = null) => layer.Operation switch
    {
        ImageOperation.Convolution => Convolution(layer),
        ImageOperation.Linear when hasBias.HasValue => new Gemm(false, true, hasBias.Value),
        ImageOperation.LayerNorm when ValidEpsilon(layer.Epsilon) =>
            new Normalization(OperationKind.LayerNormalization, -1, (float)layer.Epsilon, true),
        ImageOperation.RmsNorm when ValidEpsilon(layer.Epsilon) =>
            new Normalization(OperationKind.RMSNormalization, -1, (float)layer.Epsilon, false),
        ImageOperation.BatchNorm when ValidEpsilon(layer.Epsilon) =>
            new Normalization(OperationKind.BatchNormalization, 1, (float)layer.Epsilon, true),
        ImageOperation.AveragePool or ImageOperation.MaxPool => new Pooling(
            layer.Operation == ImageOperation.AveragePool ? OperationKind.AveragePool : OperationKind.MaxPool,
            layer.Size.Values(), layer.Stride.Values(), layer.Padding.Values(), layer.Dilation.Values(),
            layer.Operation == ImageOperation.AveragePool && layer.IncludePad),
        ImageOperation.Add => new TensorOperation(OperationKind.Add),
        ImageOperation.Multiply => new TensorOperation(OperationKind.Mul),
        ImageOperation.Softmax => new AxisOperation(OperationKind.Softmax, 1),
        ImageOperation.Flatten => new AxisOperation(OperationKind.Flatten, 1),
        ImageOperation.Concatenate => new AxisOperation(OperationKind.Concat, 1),
        ImageOperation.GlobalAveragePool => new Reduction(OperationKind.ReduceMean, [2, 3], !layer.Output.Vector),
        ImageOperation.GlobalMaxPool => new Reduction(OperationKind.ReduceMax, [2, 3], !layer.Output.Vector),
        ImageOperation.Activation when layer.Activation == "softmax" => new AxisOperation(OperationKind.Softmax, 1),
        ImageOperation.Activation => Activation(layer.Activation),
        _ => null
    };

    public static PortableOperation? Activation(string name) => PointwiseActivation.Parse(name) switch
    {
        PointwiseKind.Gelu => new Gelu(),
        PointwiseKind.TanhGelu => new Gelu(true),
        PointwiseKind.Silu => new Swish(),
        PointwiseKind.QuickGelu => new Swish(1.702f),
        PointwiseKind.Mish => new ActivationOperation(OperationKind.Mish),
        PointwiseKind.Relu => new TensorOperation(OperationKind.Relu),
        PointwiseKind.Sigmoid => new TensorOperation(OperationKind.Sigmoid),
        PointwiseKind.Tanh => new TensorOperation(OperationKind.Tanh),
        PointwiseKind.Identity => new TensorOperation(OperationKind.Identity),
        _ => null
    };

    private static bool ValidEpsilon(double value) => (float)value > 0 && float.IsFinite((float)value);
}
