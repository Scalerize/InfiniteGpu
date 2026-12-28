using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static ChannelNormalization ChannelCall(OperationKind kind, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args)
    {
        if (inputs.Count != 3 || kind == OperationKind.InstanceNormalization && !args.Flag("use_input_stats"))
            throw Unsupported();
        return new(kind, kind == OperationKind.GroupNormalization ? args.Integer("num_groups") : null,
            args.Get("eps") is { } epsilon ? FloatLiteral(epsilon) : 1e-5f);
    }

    private static Normalization NormCall(OperationKind kind, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        if (kind == OperationKind.BatchNormalization)
        {
            if (inputs.Count != 5 || args.Flag("training")) throw Unsupported();
            return new(kind, 1, FloatLiteral(args.Get("eps")), true);
        }
        bool rms = kind == OperationKind.RMSNormalization;
        if (inputs.Count < 1 || rms && inputs.Count > 2) throw Unsupported();
        var shape = args.Axes("normalized_shape");
        var source = inputs[0].Dimensions.AsSpan();
        if (shape.Length == 0 || shape.Length > source.Length || !shape.AsSpan().SequenceEqual(source[^shape.Length..]))
            throw Invalid();
        // PyTorch uses the machine epsilon of the input dtype when RMSNorm has no explicit eps.
        float epsilon = args.Get("eps") is null or AtenNone ? rms ? 1.1920929e-7f : 1e-5f : FloatLiteral(args.Get("eps"));
        return new(kind, -shape.Length, epsilon, inputs.Count == 3, inputs.Count >= 2);
    }

    private static ShapeTransform ShapeCall(LibrarySchema schema, OperationKind kind, TensorSpec input, AtenArguments args)
    {
        var dims = input.Dimensions.AsSpan();
        if (schema.Name == "_ncf_unsqueeze")
        {
            long rank = args.Integer("ndim");
            if (rank is < 2 or > 8 || dims.Length != 1) throw Unsupported();
            var channels = Enumerable.Repeat(1L, (int)rank).ToArray();
            channels[1] = dims[0];
            return new(kind, channels);
        }
        if (schema.Name == "_ncf_view")
        {
            var normalized = args.Axes("input_shape").ToArray();
            long trailing = args.Integer("normalized_ndim");
            if (normalized.Length is 0 or > 8 || trailing < 0 || trailing > normalized.Length ||
                normalized.Any(n => n is <= 0 or > int.MaxValue)) throw Unsupported();
            normalized.AsSpan(normalized.Length - (int)trailing).Fill(1);
            return new(kind, normalized);
        }
        if (schema.Name == "ravel") return new(kind, [-1]);
        if (schema.Name is "atleast_1d" or "atleast_2d" or "atleast_3d")
        {
            long[] promoted = (schema.Name, dims.Length) switch
            {
                ("atleast_1d", 0) => [1],
                ("atleast_2d", 0) => [1, 1],
                ("atleast_2d", 1) => [1, dims[0]],
                ("atleast_3d", 0) => [1, 1, 1],
                ("atleast_3d", 1) => [1, dims[0], 1],
                ("atleast_3d", 2) => [dims[0], dims[1], 1],
                _ => dims.ToArray()
            };
            return new(kind, promoted);
        }
        if (kind is OperationKind.Squeeze or OperationKind.Unsqueeze)
        {
            var axes = args.Axes("dim");
            if (axes.Length == 0 && args.Get("dim") != null) throw Unsupported();
            return new(kind, axes);
        }
        string key = schema.Name switch { "reshape" => "shape", "unflatten" => "sizes", _ => "size" };
        var shape = args.Axes(key).ToArray();
        if (shape.Contains(0)) throw Unsupported();
        if (schema.Name is "as_strided" or "as_strided_copy" or "_reshape_alias" or "_reshape_alias_copy")
        {
            // Only admit exact, non-overlapping, row-major reinterpretations of the full
            // input. RegionShapes also checks that the element count is unchanged.
            long[] strides = args.Axes("stride");
            if (strides.Length != shape.Length || args.Get("storage_offset") is not (null or AtenNone))
                throw Unsupported();
            long expected = 1;
            for (int i = shape.Length - 1; i >= 0; --i)
            {
                if (shape[i] < 1 || strides[i] != expected || shape[i] > input.Bytes / expected)
                    throw Unsupported();
                expected *= shape[i];
            }
        }
        if (schema.Name == "unflatten")
        {
            int axis = AxisIndex(args.Integer("dim"), dims.Length);
            if (shape.Length == 0) throw Unsupported();
            shape = [.. dims[..axis], .. shape, .. dims[(axis + 1)..]];
        }
        if (kind == OperationKind.Expand)
        {
            int start = shape.Length - dims.Length;
            if (start < 0 || args.Flag("implicit")) throw Unsupported();
            for (int i = start; i < shape.Length; ++i)
            {
                if (shape[i] == -1) shape[i] = dims[i - start];
                if (shape[i] != dims[i - start] && dims[i - start] != 1) throw Invalid();
            }
        }
        return new(kind, shape);
    }

    private static TensorTiling RepeatCall(string name, TensorSpec input, AtenArguments args)
    {
        if (name == "repeat_interleave")
        {
            long? axis = args.Get("dim") is AtenInteger dim ? dim.Value : null;
            var repeat = new TensorTiling(args.Integer("repeats"), axis);
            if (args.Get("output_size") is AtenInteger size)
            {
                var result = repeat.OutputShape(input.Dimensions.AsSpan());
                if (size.Value != result[axis == null ? 0 : repeat.Dimension(result.Length)]) throw Invalid();
            }
            return repeat;
        }
        var counts = args.Axes(name == "tile" ? "dims" : "repeats");
        int rank = input.Dimensions.Length;
        if (counts.Length >= rank) return new TensorTiling(counts);
        if (name == "repeat") throw Invalid();
        // torch.tile pads missing leading repeat counts, Tensor.repeat requires them.
        var padded = new long[rank];
        padded.AsSpan().Fill(1);
        counts.CopyTo(padded.AsSpan(rank - counts.Length));
        return new TensorTiling(padded);
    }

    private static GatherOperation GatherCall(LibrarySchema schema, OperationKind kind, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args)
    {
        if (schema.Name == "take_along_dim")
        {
            // Without dim ATen flattens the data and the index. It can also broadcast
            // other axes, unlike GatherElements. Admit only the exact common case.
            var x = inputs[0].Dimensions;
            var indices = inputs[1].Dimensions;
            if (args.Get("dim") is not AtenInteger axis || x.Length != indices.Length ||
                axis.Value < -x.Length || axis.Value >= x.Length) throw Unsupported();
            long dim = axis.Value < 0 ? axis.Value + x.Length : axis.Value;
            for (int i = 0; i < x.Length; ++i)
                if (i != dim && x[i] != indices[i]) throw Unsupported();
        }
        if (schema.Name == "index_select" && inputs[1].Dimensions.Length != 1 ||
            schema.Name == "embedding" && (inputs[0].Dimensions.Length != 2 || args.Integer("padding_idx", -1) < -1 ||
                args.Integer("padding_idx", -1) >= inputs[0].Dimensions[0] || args.Flag("sparse")) || args.Flag("sparse_grad"))
            throw Unsupported();
        return new(kind, args.Integer("dim"));
    }

    private static GatherAdjoint GatherBackward(string name, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        if (args.Flag("sparse") || args.Flag("sparse_grad")) throw Unsupported();
        return name switch
        {
            "embedding_backward" or "embedding_dense_backward" when !inputs[0].Dimensions.IsEmpty =>
                GatherAdjoint.Table(args.Integer("num_weights"), inputs[0].Dimensions[^1],
                    args.Integer("padding_idx", -1), args.Flag("scale_grad_by_freq")),
            "index_select_backward" => GatherAdjoint.Select(args.Integer("dim"), args.Axes("self_sizes")),
            "cummaxmin_backward" when inputs.Count == 3 && inputs[0].Matches(inputs[1]) &&
                inputs[2].Dimensions.AsSpan().SequenceEqual(inputs[0].Dimensions.AsSpan()) =>
                GatherAdjoint.Elements(args.Integer("dim")),
            "gather_backward" => GatherAdjoint.Elements(args.Integer("dim")),
            _ => throw Invalid()
        };
    }
}
