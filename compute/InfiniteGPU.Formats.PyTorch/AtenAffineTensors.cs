using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsQuantizedTensor(LibrarySchema schema) => schema.Name is
        "_make_per_tensor_quantized_tensor" or "int_repr" or "quantized_batch_norm" or
        "_make_per_channel_quantized_tensor" or "quantize_per_channel" or "q_per_channel_scales" or "q_per_channel_zero_points" or
        "quantized_max_pool1d" or "quantized_max_pool2d" or "quantized_max_pool3d" or
        "quantize_per_tensor_dynamic" || schema is { Name: "dequantize", Overload: "self" or "tensor" or "self_out" }
        or { Name: "quantize_per_tensor", Overload: "" or "tensor_qparams" or "out" or "tensor_qparams_out" };

    private static AtenBinding BindQuantizedTensor(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args)
    {
        bool signed = inputs[0].Type == ScalarType.Int8;
        if (schema.Name is "quantize_per_tensor" or "quantize_per_tensor_dynamic" or "quantize_per_channel")
            signed = args.Get("dtype") switch
            {
                AtenType { Value: ScalarType.Int8 } => true,
                AtenType { Value: ScalarType.UInt8 } => false,
                _ => throw Invalid()
            };
        var function = schema.Name switch
        {
            "_make_per_tensor_quantized_tensor" => AffineFunction.FromStorage,
            "_make_per_channel_quantized_tensor" => AffineFunction.ChannelFromStorage,
            "quantize_per_channel" => AffineFunction.ChannelQuantize,
            "q_per_channel_scales" => AffineFunction.ChannelScales,
            "q_per_channel_zero_points" => AffineFunction.ChannelZeroPoints,
            "quantize_per_tensor" when schema.Overload == "tensor_qparams" => AffineFunction.QuantizeWithInputs,
            "quantize_per_tensor" => AffineFunction.Quantize,
            "quantize_per_tensor_dynamic" when !args.Flag("reduce_range") => AffineFunction.Dynamic,
            "dequantize" => AffineFunction.Dequantize,
            "int_repr" => AffineFunction.Storage,
            "quantized_batch_norm" => AffineFunction.BatchNorm,
            "quantized_max_pool1d" or "quantized_max_pool2d" or "quantized_max_pool3d" => AffineFunction.MaxPool,
            _ => throw Unsupported()
        };
        bool normalize = function == AffineFunction.BatchNorm;
        var operation = new QuantizedTensorOperation(function, signed,
            args.Number(normalize ? "output_scale" : "scale", 1),
            checked((int)args.Integer(normalize ? "output_zero_point" : "zero_point")), args.Number("eps", 0),
            function == AffineFunction.MaxPool ? (Pooling)PoolCall(schema, OperationKind.MaxPool, inputs[0], args) : null,
            function is AffineFunction.ChannelQuantize or AffineFunction.ChannelFromStorage ? checked((int)args.Integer("axis")) : null);
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));
    }
}
