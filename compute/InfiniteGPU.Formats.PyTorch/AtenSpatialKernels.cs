using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // These names describe specific dispatcher backends, but their public
    // arguments specify a portable, typed mathematical operation. Admission
    // never grants a CUDA, MPS or MIOpen provider on the strength of the name.
    public static bool IsSpatialKernel(LibrarySchema schema) => schema.Name is
        "_mps_convolution" or "_mps_convolution_transpose" or "mps_convolution_backward" or
        "mps_convolution_transpose_backward" or "convolution_overrideable" or "convolution_backward_overrideable" or
        "_convolution_double_backward" or "cudnn_convolution" or "cudnn_convolution_transpose" or
        "cudnn_convolution_relu" or "cudnn_convolution_add_relu" or "cudnn_affine_grid_generator" or
        "cudnn_affine_grid_generator_backward" or "cudnn_grid_sampler" or "cudnn_grid_sampler_backward" or
        "miopen_convolution" or "miopen_convolution_transpose" or "miopen_depthwise_convolution" or
        "miopen_convolution_relu" or "miopen_convolution_add_relu";

    private static AtenBinding SpatialKernel(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int projection)
    {
        if (inputs.Any(i => i.Type != ScalarType.Float32 || i.VariableAxis.HasValue) ||
            args.Flag("benchmark") || args.Flag("deterministic") || args.Flag("allow_tf32"))
            throw Unsupported();
        // These paths do not reorder nullable ports: a missing final bias
        // is the only optional tensor that can be dropped.
        if (inputs.Count != schema.Inputs.Length && (inputs.Count + 1 != schema.Inputs.Length ||
            schema.Inputs[^1] is not { Name: "bias", Nullable: true })) throw Unsupported();
        string name = schema.Name;
        if (name is "cudnn_grid_sampler" or "cudnn_grid_sampler_backward")
        {
            var sampling = new GridSampling(4, GridInterpolation.Linear, GridPadding.Zeros, true);
            return name == "cudnn_grid_sampler" ? Bind(sampling,0,1) :
                Bind(new GridAdjoint(sampling, projection == 1),2,0,1);
        }
        if (name is "cudnn_affine_grid_generator" or "cudnn_affine_grid_generator_backward")
        {
            var grid = new AffineGrid([args.Integer("N"),args.Integer("C"),args.Integer("H"),args.Integer("W")], true);
            return name == "cudnn_affine_grid_generator" ? Bind(grid,0) : Bind(new GridAdjoint(grid),0);
        }

        bool doubleBackward = name == "_convolution_double_backward";
        bool apple = name is "mps_convolution_backward" or "mps_convolution_transpose_backward";
        bool backward = apple || name == "convolution_backward_overrideable";
        bool transpose = name is "_mps_convolution_transpose" or "cudnn_convolution_transpose" or
            "miopen_convolution_transpose" or "mps_convolution_transpose_backward" || args.Flag("transposed");
        int source = doubleBackward ? 5 : backward && !apple ? 1 : 0;
        int rank = inputs[source].Dimensions.Length - 2;
        long[] stride = args.Axes("stride"), dilation = args.Axes("dilation"), padding = args.Axes("padding");
        long[] extra = args.Axes("output_padding");
        long groups = args.Integer("groups", 1);
        if (rank is < 1 or > 3 || stride.Length != rank || dilation.Length != rank || padding.Length != rank ||
            (transpose ? extra.Length != rank : extra.Length != 0 && (extra.Length != rank || extra.Any(v => v != 0))) ||
            name is "miopen_depthwise_convolution" && groups != inputs[0].Dimensions[1]) throw Invalid();
        Convolution Window(bool bias = true) => new(rank, groups, bias, stride, padding, dilation);
        TransposedConvolution Inverse(bool bias) => new(rank, groups, bias, stride, padding, dilation, extra);
        if (doubleBackward)
        {
            if (transpose || args.Axes("output_mask") is not [1,1,1] ||
                !inputs[0].Matches(inputs[5]) || !inputs[1].Matches(inputs[4])) throw Unsupported();
            var window = Window();
            var expected = RegionShapes.Infer(window, [inputs[5],inputs[4],inputs[2]]);
            if (!expected.Matches(inputs[3])) throw Invalid();
            return projection switch
            {
                // d(dY) = Conv(dX,W) + Conv(X,dW) + db.
                0 => Bind(new ConvolutionCombination(window,true,null),0,4,2,5,1),
                1 => Bind(new ConvolutionGradient(window,0),3,5,1),
                _ => Bind(new ConvolutionGradient(window,1),3,0,4)
            };
        }
        if (backward)
        {
            long[] mask = args.Axes("output_mask");
            if (mask.Length != schema.Outputs.Length || mask.Any(v => v != 1)) throw Unsupported();
            int dy = apple ? 1 : 0;
            if (!transpose) return Bind(new ConvolutionGradient(Window(),projection),dy,source,2);
            if (!RegionShapes.Infer(Inverse(false),[inputs[source],inputs[2]]).Matches(inputs[dy])) throw Invalid();
            // The input derivative of a transposed convolution is an ordinary
            // convolution; its filter derivative exchanges input and seed.
            return projection switch
            {
                0 => Bind(Window(false),dy,2),
                1 => Bind(new ConvolutionGradient(Window(),1),source,dy,2),
                _ => Bind(new Reduction(OperationKind.ReduceSum,
                    [0, .. Enumerable.Range(2,rank).Select(i => (long)i)], false),dy)
            };
        }
        if (name.EndsWith("_relu", StringComparison.Ordinal))
        {
            bool add = name.EndsWith("_add_relu", StringComparison.Ordinal);
            bool bias = inputs.Count == (add ? 4 : 3);
            float? residual = add ? args.Get("alpha") is null or AtenNone ? 1f : FloatLiteral(args.Get("alpha")) : null;
            var combined = new ConvolutionCombination(Window(bias),false,residual);
            return add && bias ? Bind(combined,0,1,3,2) : Bind(combined, [.. Enumerable.Range(0, inputs.Count)]);
        }
        ConvolutionOperation operation = transpose ? Inverse(inputs.Count == 3) : Window(inputs.Count == 3);
        return Bind(operation, [.. Enumerable.Range(0, inputs.Count)]);

        AtenBinding Bind(PortableOperation op, params int[] order) =>
            new(op, order, [], RegionShapes.Infer(op, [.. order.Select(i => inputs[i])]));
    }
}
