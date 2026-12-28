using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static TensorOperation ParametricRelu(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs)
    {
        var shape = inputs[0].Dimensions;
        var slope = inputs[1].Dimensions;
        // ATen prelu applies its vector on channel axis 1, whereas ONNX broadcasts
        // from the right. A vector larger than one therefore needs a rank-two input.
        if (schema.Name == "prelu" && (slope.Length > 1 ||
            slope.Length == 1 && slope[0] != 1 && (shape.Length != 2 || shape[1] != slope[0])))
            throw Unsupported();
        return new(OperationKind.PRelu);
    }

    private static PortableOperation PoolCall(LibrarySchema schema, OperationKind kind, TensorSpec input, AtenArguments args)
    {
        bool gradient = kind == OperationKind.AveragePoolGradient;
        int suffix = gradient ? "_backward".Length : 0;
        int rank = schema.Name[^(2 + suffix)] - '0';
        if (rank is < 1 or > 3 || input.Dimensions.Length != rank + 2 ||
            args.Flag("ceil_mode") || args.Get("divisor_override") is not (null or AtenNone))
            throw Unsupported();
        if (gradient)
        {
            if (schema.Name.StartsWith("_adaptive_", StringComparison.Ordinal))
                return new AveragePoolAdjoint(rank);
            kind = OperationKind.AveragePool;
        }
        if (kind == OperationKind.GlobalAveragePool)
        {
            // Adaptive pooling requires one output size for every spatial dimension.
            var output = args.Axes("output_size");
            if (output.Length != rank || output.Any(n => n != 1)) throw Unsupported();
            return new TensorOperation(kind);
        }
        var windows = PoolWindows(kind, rank, args);
        return gradient ? new AveragePoolAdjoint(rank, windows) : windows;
    }

    private static Pooling PoolWindows(OperationKind kind, int rank, AtenArguments args)
    {
        long[] kernel = Spatial("kernel_size");
        long[] strides = args.Axes("stride").Length == 0 ? kernel : Spatial("stride");
        long[] padding = args.Get("padding") == null ? new long[rank] : Spatial("padding");
        for (int i = 0; i < rank; ++i)
            if (padding[i] > kernel[i] / 2) throw Invalid();
        return new Pooling(kind, kernel, strides, padding,
            args.Get("dilation") == null ? [] : Spatial("dilation"),
            kind == OperationKind.AveragePool && args.Get("count_include_pad") is not AtenFlag { Value: false });

        long[] Spatial(string axis)
        {
            var sizes = args.Axes(axis);
            if (sizes.Length == 1) return Enumerable.Repeat(sizes[0], rank).ToArray();
            return sizes.Length == rank ? sizes : throw Invalid();
        }
    }

    private static ConvolutionOperation ConvolutionCall(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        int rank = inputs[0].Dimensions.Length - 2;
        if (rank is < 1 or > 3 || inputs[1].Dimensions.Length != rank + 2) throw Invalid();
        int required = schema.Name switch
        {
            "conv1d" or "conv_transpose1d" => 1,
            "conv_transpose2d" or "slow_conv_transpose2d" => 2,
            "conv_transpose3d" or "slow_conv_transpose3d" => 3,
            "conv2d" or "thnn_conv2d" or "_slow_conv2d_forward" or "slow_conv_dilated2d" or "_conv_depthwise2d"
                or "_nnpack_spatial_convolution" => 2,
            "conv3d" or "slow_conv3d" or "slow_conv3d_forward" or "slow_conv_dilated3d" or "conv_depthwise3d" => 3,
            _ => rank
        };
        bool transposed = args.Flag("transposed") || schema.Name is "conv_transpose1d" or "conv_transpose2d"
            or "conv_transpose3d" or "slow_conv_transpose2d" or "slow_conv_transpose3d";
        if (rank != required || args.Flag("benchmark") || args.Flag("deterministic") ||
            args.Flag("cudnn_enabled") || args.Flag("allow_tf32")) throw Unsupported();
        var kernel = inputs[1].Dimensions.AsSpan()[2..];
        if (args.Get("kernel_size") is AtenIntegers sizes && !sizes.Values.AsSpan().SequenceEqual(kernel))
            throw Invalid();
        long[] strides = Spatial("stride", 1);
        long[] dilation = Spatial("dilation", 1);
        long[] padding;
        if (args.Get("padding") is AtenText mode)
        {
            if (mode.Value == "valid") padding = new long[rank];
            else if (mode.Value == "same" && strides.All(s => s == 1))
            {
                padding = new long[rank * 2];
                for (int i = 0; i < rank; ++i)
                {
                    long total = checked((kernel[i] - 1) * dilation[i]);
                    padding[i] = total / 2;
                    padding[rank + i] = total - padding[i];
                }
            }
            else throw Unsupported();
        }
        else padding = Spatial("padding", 0);
        long groups = schema.Name is "_conv_depthwise2d" or "conv_depthwise3d"
            ? inputs[0].Dimensions[1] : args.Integer("groups", 1);
        if (transposed)
            return new TransposedConvolution(rank, groups, inputs.Count == 3, strides, padding, dilation,
                Spatial("output_padding", 0));
        if (args.Get("output_padding") != null && Spatial("output_padding", 0).Any(v => v != 0)) throw Unsupported();
        // Numeric ATen padding is symmetric. "same" can require a different
        // trailing pad, which already uses the common operation's two-sided form.
        return padding.Length == rank * 2
            ? new Convolution(rank, groups, inputs.Count == 3, strides, padding, dilation)
            : TorchOperations.Convolution(rank, groups, inputs.Count == 3, strides, padding, dilation);

        long[] Spatial(string name, long standard)
        {
            if (args.Get(name) == null) return Enumerable.Repeat(standard, rank).ToArray();
            var raw = args.Axes(name);
            if (raw.Length == 1) return Enumerable.Repeat(raw[0], rank).ToArray();
            return raw.Length == rank ? raw : throw Invalid();
        }
    }

    // A native BatchedTensor hides an axis. Keep the physical tensor unchanged
    // until the very next call restores exactly that level at a new position.
    public static AtenBinding BindRestoredAxis(TensorSpec data, AtenArguments enter, AtenArguments exit)
    {
        enter.Validate(Resolve("_add_batch_dim", "")!);
        exit.Validate(Resolve("_remove_batch_dim", "")!);
        long from = enter.Integer("batch_dim"), to = exit.Integer("out_dim"), level = enter.Integer("level");
        var axes = data.Dimensions;
        if (data.Type != ScalarType.Float32 || data.VariableAxis != null || axes.Length is < 1 or > 8 ||
            level is < 1 or > 63 || exit.Integer("level") != level || (ulong)from >= (uint)axes.Length ||
            (ulong)to >= (uint)axes.Length || exit.Integer("batch_size") != axes[(int)from]) throw Unsupported();
        return BindCall(Resolve("movedim", "int")!, [data],
            new(new AtenInteger("source", from), new AtenInteger("destination", to)), internalView: true);
    }

    private static TensorOperation MatrixCall(LibrarySchema schema, TensorSpec[] inputs, AtenArguments args)
    {
        int left = inputs[0].Dimensions.Length;
        int right = inputs[1].Dimensions.Length;
        bool valid = schema.Name switch
        {
            "mm" => left == 2 && right == 2,
            "mv" => left == 2 && right == 1,
            "bmm" => left == 3 && right == 3 && inputs[0].Dimensions[0] == inputs[1].Dimensions[0],
            // The equal-size FP32 3-D case in GroupedMMUtils.h is a single bmm.
            // No offset, bias, promotion or broadcasting. Dense row strides must
            // be 16-byte multiples for both operands and the result.
            "_grouped_mm" => inputs.Length == 2 && left == 3 && right == 3 &&
                inputs[0].Type == ScalarType.Float32 && inputs[1].Type == ScalarType.Float32 &&
                inputs[0].Dimensions[0] == inputs[1].Dimensions[0] &&
                inputs[0].Dimensions[2] == inputs[1].Dimensions[1] &&
                inputs[0].Dimensions[2] % 4 == 0 && inputs[1].Dimensions[2] % 4 == 0 &&
                args.Get("out_dtype") is null or AtenNone or AtenType { Value: ScalarType.Float32 },
            "dot" or "vdot" or "inner" => left == 1 && right == 1,
            "linalg_vecdot" => left == 1 && right == 1 && args.Integer("dim", -1) is 0 or -1,
            "matmul" or "linalg_matmul" => true,
            _ => false
        };
        return valid ? new(OperationKind.MatMul) : throw Invalid();
    }

    private static StatisticalReduction StatisticsCall(LibrarySchema schema, OperationKind kind,
        TensorSpec input, AtenArguments args, int output)
    {
        if (schema.Name is "_is_all_true" or "_is_any_true" && input.Type != ScalarType.Bool) throw Invalid();
        long[] axes = args.Axes("dim");
        bool elementwise = kind is OperationKind.ReduceAll or OperationKind.ReduceAny &&
            args.Get("dim") is AtenIntegers { Values.Length: 0 };
        if (input.Dimensions.IsEmpty && axes is [0 or -1]) axes = [];
        double correction = kind is OperationKind.Variance or OperationKind.StandardDeviation
            ? args.Get("unbiased") is AtenFlag { Value: false } ? 0 : args.Number("correction", 1)
            : 0;
        return new(kind, axes, args.Flag("keepdim"), correction, elementwise, returnMean: output == 1);
    }

    private static Reduction ReduceCall(LibrarySchema schema, OperationKind kind, int rank, AtenArguments args)
    {
        long[] axes = args.Axes("dim");
        if (kind == OperationKind.ReduceLogSumExp && axes.Length == 0) throw Unsupported();
        if (kind == OperationKind.ReduceL2)
        {
            if (args.Number("p", 2) != 2) throw Unsupported();
            switch (schema.Name)
            {
                case "norm_except_dim":
                    long keep = args.Integer("dim");
                    if (rank < 2 || keep < 0 || keep >= rank || args.Integer("pow", 2) != 2) throw Unsupported();
                    return new(kind, [.. Enumerable.Range(0, rank).Where(i => i != keep).Select(i => (long)i)], true);
                case "frobenius_norm" when axes.Length > 2:
                    throw Unsupported();
                case "linalg_matrix_norm":
                    if (args.Get("ord") is AtenText { Value: not "fro" }) throw Unsupported();
                    if (args.Get("dim") == null) axes = [-2, -1];
                    if (axes.Length != 2) throw Invalid();
                    break;
                case "linalg_norm" when schema.Overload == "ord_str":
                    if (args.Get("ord") is not AtenText { Value: "fro" }) throw Unsupported();
                    if (args.Get("dim") is null or AtenNone)
                    {
                        if (rank != 2) throw Invalid();
                        axes = [0, 1];
                    }
                    if (axes.Length != 2) throw Invalid();
                    break;
                case "linalg_norm":
                    if (axes.Length > 2 || args.Get("ord") is not (null or AtenNone)) throw Unsupported();
                    break;
                case "linalg_vector_norm" when args.Number("ord", 2) != 2:
                    throw Unsupported();
            }
        }
        if (rank == 0 && axes is [0 or -1]) axes = [];
        return new(kind, axes, args.Flag("keepdim"));
    }

    private static AxisOperation Concatenate(LibrarySchema schema, int rank, AtenArguments args) =>
        new(OperationKind.Concat, schema.Name switch
        {
            "hstack" when rank >= 1 => rank == 1 ? 0 : 1,
            "vstack" or "row_stack" when rank >= 2 => 0,
            "column_stack" when rank >= 2 => 1,
            "dstack" when rank >= 3 => 2,
            "cat" or "concat" or "concatenate" => args.Integer("dim"),
            _ => throw Unsupported()
        });

    private static PortableOperation FlattenCall(TensorSpec input, AtenArguments args)
    {
        int rank = input.Dimensions.Length;
        int start = AxisIndex(args.Integer("start_dim"), rank);
        int end = AxisIndex(args.Integer("end_dim", -1), rank);
        if (rank == 0 || end < start || input.VariableAxis != null) throw Unsupported();
        if (end - start == rank - 2)
            return new AxisOperation(OperationKind.Flatten, start == 0 ? rank - 1 : 1);

        // ONNX Flatten always has two axes. A named ATen range can leave
        // any number of axes, including just one consolidated dimension.
        Span<long> dimensions = stackalloc long[rank - (end - start)];
        input.Dimensions.AsSpan(0, start).CopyTo(dimensions);
        long count = 1;
        for (int i = start; i <= end; ++i) count = checked(count * input.Dimensions[i]);
        dimensions[start] = count;
        input.Dimensions.AsSpan()[(end + 1)..].CopyTo(dimensions[(start + 1)..]);
        return new ShapeTransform(OperationKind.Reshape, dimensions);
    }

    private static Transpose Reorder(LibrarySchema schema, int rank, AtenArguments args)
    {
        if (rank < 1) throw Unsupported();
        long[] axes = Enumerable.Range(0, rank).Select(i => (long)i).ToArray();
        switch (schema.Name)
        {
            case "permute" or "permute_copy":
                axes = args.Axes("dims").Select(i => (long)AxisIndex(i, rank)).ToArray();
                break;
            case "numpy_T":
                Array.Reverse(axes);
                break;
            case "moveaxis" or "movedim":
                int[] from = args.Axes("source").Select(i => AxisIndex(i, rank)).ToArray();
                int[] to = args.Axes("destination").Select(i => AxisIndex(i, rank)).ToArray();
                if (from.Length != to.Length || from.Distinct().Count() != from.Length || to.Distinct().Count() != to.Length)
                    throw Invalid();
                var order = Enumerable.Range(0, rank).Except(from).ToList();
                foreach (var (position, value) in to.Zip(from).OrderBy(p => p.First))
                    order.Insert(position, value);
                axes = order.Select(i => (long)i).ToArray();
                break;
            case "transpose" or "transpose_copy" or "swapdims" or "swapaxes":
                bool swap = schema.Name == "swapaxes";
                int a = AxisIndex(args.Integer(swap ? "axis0" : "dim0"), rank);
                int b = AxisIndex(args.Integer(swap ? "axis1" : "dim1"), rank);
                (axes[a], axes[b]) = (axes[b], axes[a]);
                break;
            case "t" or "t_copy" or "matrix_H" when rank == 2:
            case "mT" or "mH" or "adjoint" when rank >= 2:
                (axes[^1], axes[^2]) = (axes[^2], axes[^1]);
                break;
            default:
                throw Unsupported();
        }
        return new(axes);
    }

    private static int AxisIndex(long value, int rank) =>
        value < -rank || value >= rank ? throw Invalid() : (int)(value < 0 ? value + rank : value);
}
