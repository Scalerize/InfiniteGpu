using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding AdjointCall(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int projection)
    {
        if (inputs.Count != schema.Inputs.Length || inputs.Any(x => x.Type != ScalarType.Float32))
            throw Invalid();
        int[] operands = [.. Enumerable.Range(0, inputs.Count)];
        PortableOperation operation;
        switch (schema.Name)
        {
            case "conv_tbc":
                operation = new TemporalConvolution(args.Integer("pad"));
                break;
            case "conv_tbc_backward":
                var temporal = new TemporalConvolution(args.Integer("pad"));
                operation = new ConvolutionGradient(temporal.Window, projection, temporal: true);
                break;
            case "linear_backward":
                if (args.Axes("output_mask") is not [1, 1, 1]) throw Unsupported();
                operands = [1, 0, 2];
                operation = new ProductGradient(true, projection);
                break;
            case "matmul_backward":
                if (args.Axes("mask") is not [1, 1]) throw Unsupported();
                operation = new ProductGradient(false, projection);
                break;
            case "_slow_conv2d_backward":
            case "convolution_backward":
                int rank = inputs[1].Dimensions.Length - 2;
                bool slow = schema.Name == "_slow_conv2d_backward";
                if (rank is < 1 or > 3 || args.Axes("output_mask") is not [1, 1, 1] ||
                    args.Axes("padding").Length != rank || args.Axes("stride").Length != rank ||
                    inputs[2].Dimensions.Length != rank + 2 ||
                    (slow ? rank != 2 || !inputs[2].Dimensions.AsSpan()[2..].SequenceEqual(args.Axes("kernel_size")) :
                        args.Flag("transposed") || args.Axes("dilation").Length != rank ||
                        args.Axes("bias_sizes") is not [var channels] || channels != inputs[2].Dimensions[0] ||
                        args.Axes("output_padding").Length != rank || args.Axes("output_padding").Any(v => v != 0)))
                    throw Unsupported();
                var window = new Convolution(rank, args.Integer("groups", 1), true,
                    args.Axes("stride"), args.Axes("padding"), args.Axes("dilation"));
                operation = new ConvolutionGradient(window, projection);
                break;
            default:
                throw Unsupported();
        }
        var result = RegionShapes.Infer(operation, Array.ConvertAll(operands, i => inputs[i]));
        return new(operation, operands, [], result);
    }
}
