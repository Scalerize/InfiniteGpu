using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsAffineSimulation(LibrarySchema schema) =>
        schema.Name is "_fake_quantize_learnable_per_channel_affine" or
            "_fake_quantize_learnable_per_tensor_affine" or
            "_fake_quantize_learnable_per_channel_affine_backward" or
            "_fake_quantize_learnable_per_tensor_affine_backward" or
            "_fake_quantize_per_tensor_affine_cachemask_tensor_qparams" or
            "fake_quantize_per_channel_affine" or "fake_quantize_per_channel_affine_cachemask" or
            "fake_quantize_per_tensor_affine_cachemask" ||
        schema is { Name: "fake_quantize_per_tensor_affine", Overload: "tensor_qparams" };

    private static AtenBinding BindSimulation(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        bool channel = schema.Name.Contains("_per_channel_", StringComparison.Ordinal);
        bool scalar = schema.Name == "fake_quantize_per_tensor_affine_cachemask";
        var simulation = new AffineSimulation(
            channel ? checked((int)args.Integer("axis")) : null,
            checked((int)args.Integer("quant_min")), checked((int)args.Integer("quant_max")), output,
            schema.Name.StartsWith("_fake_quantize_learnable_", StringComparison.Ordinal),
            schema.Name.EndsWith("_backward", StringComparison.Ordinal),
            schema.Name == "_fake_quantize_per_tensor_affine_cachemask_tensor_qparams",
            (float)args.Number("grad_factor", 1),
            scalar ? FloatLiteral(args.Get("scale")) : null, checked((int)args.Integer("zero_point")));
        return new(simulation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(simulation, [.. inputs]));
    }
}
