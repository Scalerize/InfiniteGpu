using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // A blocked layout never crosses a port. These names represent logical
    // transitions in an FX graph whose tensor values stay in FP32.
    public static bool IsBlockedLayout(string name) => name is
        "to_mkldnn" or "to_mkldnn_backward" or "_mkldnn_reshape" or "_mkldnn_transpose" or "_mkldnn_transpose_" or
        "mkldnn_reorder_conv2d_weight" or "mkldnn_reorder_conv3d_weight" or
        "mkldnn_linear" or "mkldnn_convolution" or "mkldnn_max_pool2d" or "mkldnn_max_pool3d" or
        "mkldnn_max_pool2d_backward" or "mkldnn_max_pool3d_backward" or
        "mkldnn_adaptive_avg_pool2d" or "mkldnn_adaptive_avg_pool2d_backward" or
        "mkldnn_linear_backward_input" or "mkldnn_linear_backward_weights" or "mkldnn_linear_backward";

    public static bool BlockedOperand(string name, int index) => name switch
    {
        "to_mkldnn" => false,
        "mkldnn_max_pool2d_backward" or "mkldnn_max_pool3d_backward" => index is 0 or 1 or 2,
        "mkldnn_linear_backward" or "mkldnn_linear_backward_weights" or
            "mkldnn_adaptive_avg_pool2d_backward" => index is 0 or 1,
        _ => index == 0
    };

    public static bool BlockedResult(string name, int output) =>
        name is not ("to_dense" or "_to_dense" or "to_mkldnn_backward" or "mkldnn_linear_backward_weights") &&
        (name != "mkldnn_linear_backward" || output == 0);

    public static AtenBinding BindBlockedLayout(LibrarySchema schema, TensorSpec[] inputs,
        AtenArguments settings, int output, bool retainPositions)
    {
        bool poolGradient = schema.Name is "mkldnn_max_pool2d_backward" or "mkldnn_max_pool3d_backward";
        if (schema.Overload != "" || Kind(schema) == null || schema.WritesState ||
            (uint)output >= schema.Outputs.Length || inputs.Length == 0 ||
            inputs.Length > schema.Inputs.Length || schema.Inputs.Skip(inputs.Length).Any(s => !s.Nullable) ||
            inputs.Any(t => t.VariableAxis != null || t.Dimensions.Length is < 1 or > 5))
            throw Unsupported();
        for (int i = 0; i < inputs.Length; ++i)
            if (inputs[i].Type != (poolGradient && i == 1 ? ScalarType.Int64 : ScalarType.Float32))
                throw Unsupported();
        settings.Validate(schema);
        var shape = inputs[0].Dimensions;
        switch (schema.Name)
        {
            case "to_mkldnn":
            case "to_dense":
            case "_to_dense":
            case "to_mkldnn_backward":
                if (settings.Get("dtype") is not (null or AtenNone or AtenType { Value: ScalarType.Float32 }) ||
                    inputs.Length > 1 && !inputs[0].Matches(inputs[1])) throw Unsupported();
                return new(new TensorOperation(OperationKind.Identity), [0], [], inputs[0]);
            case "mkldnn_reorder_conv2d_weight":
            case "mkldnn_reorder_conv3d_weight":
                // A reordering changes the descriptor, not logical weights.
                // Exclude the obsolete grouped shape and channel-last hint.
                int axes = schema.Name == "mkldnn_reorder_conv2d_weight" ? 2 : 3;
                if (shape.Length != axes + 2 || settings.Get("input_size") is not (null or AtenNone) ||
                    settings.Integer("groups", 1) != 1 || !Canonical("padding", 0) ||
                    !Canonical("stride", 1) || !Canonical("dilation", 1)) throw Unsupported();
                return new(new TensorOperation(OperationKind.Identity), [0], [], inputs[0]);

                bool Canonical(string field, long expected)
                {
                    if (settings.Get(field) == null) return true;
                    var values = settings.Axes(field);
                    return values.Length == axes && values.All(v => v == expected);
                }
            case "_mkldnn_reshape":
                var view = Forward("reshape");
                if (view.Result.Dimensions.Length is < 1 or > 5) throw Unsupported();
                return view;
            case "_mkldnn_transpose":
                return Forward("transpose", "int");
            case "mkldnn_linear":
                if (shape.Length != 2 || inputs[1].Dimensions.Length != 2) throw Unsupported();
                return Forward("linear");
            case "mkldnn_convolution":
                if (shape.Length is not (4 or 5) || inputs[1].Dimensions.Length != shape.Length)
                    throw Unsupported();
                return Forward(shape.Length == 4 ? "conv2d" : "conv3d");
            case "mkldnn_max_pool2d":
            case "mkldnn_max_pool3d":
                if (settings.Axes("dilation").Any(n => n != 1)) throw Unsupported();
                if (retainPositions)
                {
                    var positions = schema.Name["mkldnn_".Length..] + "_with_indices";
                    return BindCall(Resolve(positions, "")!, inputs, settings, output: 1);
                }
                return Forward(schema.Name["mkldnn_".Length..]);
            case "mkldnn_max_pool2d_backward":
            case "mkldnn_max_pool3d_backward":
                string reverse = schema.Name == "mkldnn_max_pool2d_backward"
                    ? "max_pool2d_with_indices_backward" : "max_pool3d_with_indices_backward";
                var gradientPool = BindCall(Resolve(reverse, "")!, [inputs[0], inputs[2], inputs[1]], settings);
                return gradientPool with { Operands = [0, 2, 1] };
            case "mkldnn_adaptive_avg_pool2d":
            case "mkldnn_adaptive_avg_pool2d_backward":
                bool gradient = inputs.Length == 2;
                if (gradient && shape.Length != 4) throw Unsupported();
                var source = inputs[^1].Dimensions;
                var dims = gradient ? shape.AsSpan()[2..] : settings.Axes("output_size").AsSpan();
                if (source.Length != 4 || dims.Length != 2 || dims[0] <= 0 || dims[1] <= 0 ||
                    source[2] % dims[0] != 0 || source[3] % dims[1] != 0) throw Unsupported();
                if (dims[0] == 1 && dims[1] == 1)
                    return Forward(gradient ? "_adaptive_avg_pool2d_backward" : "adaptive_avg_pool2d");
                // Exact divisibility makes the adaptive groups disjoint windows.
                // Use the very same kernel and strides on the return path.
                var kernel = new AtenArguments(new AtenIntegers("kernel_size",
                    [source[2] / dims[0], source[3] / dims[1]]));
                if (!gradient) return BindCall(Resolve("avg_pool2d", "")!, inputs, kernel);
                var reverseAverage = new AveragePoolAdjoint(2, PoolWindows(OperationKind.AveragePool, 2, kernel));
                return new(reverseAverage, [0, 1], [], RegionShapes.Infer(reverseAverage, inputs));
            case "mkldnn_linear_backward_input":
                if (shape.Length != 2 || inputs[1].Dimensions.Length != 2) throw Unsupported();
                var result = BindCall(Resolve("matmul", "")!, inputs, new());
                if (!result.Result.Dimensions.AsSpan().SequenceEqual(settings.Axes("input_size")))
                    throw Invalid();
                return result;
            case "mkldnn_linear_backward":
                return Forward("linear_backward");
            case "mkldnn_linear_backward_weights":
                if (!settings.Flag("bias_defined")) throw Unsupported();
                var adjoint = BindCall(Resolve("linear_backward", "")!, [inputs[1], inputs[0], inputs[2]],
                    new(new AtenIntegers("output_mask", [1, 1, 1])), output: output + 1);
                return adjoint with { Operands = [0, 1, 2] };
            default:
                throw Unsupported();
        }

        AtenBinding Forward(string name, string overload = "") =>
            BindCall(Resolve(name, overload)!, inputs, settings, internalView: true, output: output);
    }
}

