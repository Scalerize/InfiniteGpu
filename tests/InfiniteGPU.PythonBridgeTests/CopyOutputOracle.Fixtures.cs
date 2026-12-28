using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class CopyOutputOracle
{
    private sealed record Case(FxTensor[] Inputs, FxAtenCall Allocation, FxAtenCall Write, FxTensor Expected)
    {
        internal FxRegion Region => new(0, Inputs.Length,
            [Call(Allocation), Call(Write), Clone(Inputs.Length + 1)], [Inputs.Length + 2]);
    }

    private static Case Sample(LibrarySchema schema)
    {
        float[] data = [1, 2, 3, 4, 5, 6];
        FxTensor[] inputs = [Float([2, 3], data)];
        var pure = AtenOperations.FunctionalEquivalent(schema)!;
        var dim = new AtenInteger("dim", 1);
        var size = new AtenIntegers("size", [3, 2]);
        var stride = new AtenIntegers("stride", [2, 1]);
        var slice = new FxAtenCall("narrow_copy", "", [0], new(dim, new AtenInteger("start", 0), new AtenInteger("length", 2)));
        if (AtenOperations.Kind(pure) == OperationKind.EmbeddingBagGradient)
        {
            var sample = GatherGradientOracle.BagAdjoint(pure.Name);
            inputs = sample.Inputs;
            var allocation = sample.OutputShape!.Length == 2 ? new FxAtenCall("clone", "", [0], new())
                : new FxAtenCall("select_copy", "int", [0], new(dim, new AtenInteger("index", 0)));
            return Make(sample.OutputShape!, sample.Expected, sample.Arguments, allocation);
        }
        if (AtenOperations.Kind(pure) == OperationKind.SearchSorted)
        {
            var bounds = Float([3], [0, 3, 7]);
            var right = new AtenFlag("right", true);
            if (schema.Overload == "Scalar_out")
                return new([bounds], new("argmax", "", [0], new()),
                    new(schema.Name, schema.Overload, [0, 1], new(new AtenInteger("self", 0), right)),
                    InsertionOracle.Longs([], [1]));
            var queries = Float([2, 2], [1, 0, 3, 5]);
            bool bucket = schema.Name == "bucketize";
            return new(bucket ? [queries, bounds] : [bounds, queries],
                new("argsort", "stable", [bucket ? 0 : 1], new(new AtenFlag("stable", true))),
                new(schema.Name, schema.Overload, [0, 1, 2], new(right)),
                InsertionOracle.Longs([2, 2], [1, 1, 2, 2]));
        }
        if (AtenOperations.Kind(pure) == OperationKind.Quantile)
        {
            var sample = QuantileOracle.Cases(pure).First();
            inputs = sample.Inputs;
            if (pure.Name is "median" or "nanmedian")
                return Make(sample.OutputShape!, sample.Expected, sample.Arguments, new("select_copy", "int", [0],
                    new(new AtenInteger("dim", 0), new AtenInteger("index", 0))));
            var allocate = new FxAtenCall("narrow_copy", "", [0], new(new AtenInteger("dim", 1),
                new AtenInteger("start", 0), new AtenInteger("length", 1)));
            return Make(sample.OutputShape!, sample.Expected, sample.Arguments, allocate);
        }
        if (AtenOperations.Kind(pure) == OperationKind.MaxUnpool)
        {
            var sample = UnpoolOracle.Cases(pure).First();
            inputs = sample.Inputs;
            var allocate = new FxAtenCall("constant_pad_nd", "", [0], new(new AtenIntegers("pad", [0, 3])));
            return Make(sample.OutputShape!, sample.Expected, sample.Arguments, allocate);
        }
        if (AtenOperations.Kind(pure) == OperationKind.IndexedMaxPoolGradient)
        {
            var sample = PoolGradientOracle.Cases(pure).First();
            inputs = sample.Inputs;
            return Make(sample.OutputShape!, sample.Expected, sample.Arguments, new("clone", "", [1], new()));
        }
        if (AtenOperations.Kind(pure) == OperationKind.AveragePoolGradient)
        {
            var sample = AverageGradientOracle.Cases(pure).First();
            inputs = sample.Inputs;
            return Make(sample.OutputShape!, sample.Expected, sample.Arguments, new("clone", "", [1], new()));
        }
        if (AtenOperations.Kind(pure) == OperationKind.ResizeGradient)
        {
            var sample = ResizeGradientOracle.Cases(pure).First();
            inputs = sample.Inputs;
            var allocate = new FxAtenCall("narrow_copy", "", [0], new(new AtenInteger("dim", -1),
                new AtenInteger("start", 0), new AtenInteger("length", 2)));
            return Make(sample.OutputShape!, sample.Expected, sample.Arguments, allocate);
        }
        switch (schema.Name)
        {
            case "linalg_matrix_norm":
                inputs = [Float([1, 3], [1, -3, 2])];
                return Make([1, 1], [3], new(new AtenInteger("ord", 1), new AtenFlag("keepdim", true)),
                    new("narrow_copy", "", [0], new(dim, new AtenInteger("start", 0), new AtenInteger("length", 1))));
            case "tensordot" or "cross" or "linalg_cross" or "kron" or "chain_matmul" or "linalg_multi_dot" or "_addmm_activation":
            {
                var sample = DenseProductOracle.Cases(pure).First();
                inputs = sample.Inputs;
                return Make(sample.OutputShape!, sample.Expected, sample.Arguments, new("clone", "", [0], new()));
            }
            case "dist" or "_pdist_forward" or "_pdist_backward" or "_cdist_forward" or "_cdist_backward" or "_euclidean_dist":
            {
                var sample = MetricOracle.Cases(pure).First();
                inputs = sample.Inputs;
                var allocation = schema.Name switch
                {
                    "dist" => new FxAtenCall("select_copy", "int", [0], new(new AtenInteger("dim", 0), new AtenInteger("index", 0))),
                    "_pdist_forward" => new FxAtenCall("select_copy", "int", [0], new(dim, new AtenInteger("index", 0))),
                    "_pdist_backward" or "_cdist_backward" => new FxAtenCall("clone", "", [1], new()),
                    _ => new FxAtenCall("clone", "", [0], new())
                };
                return Make(sample.OutputShape!, sample.Expected, sample.Arguments, allocation);
            }
            case "_masked_softmax" or "_masked_softmax_backward":
            {
                var sample = MaskedSoftmaxOracle.Cases(pure).First();
                inputs = sample.Inputs;
                return Make(inputs[0].Shape, sample.Expected, sample.Arguments, new("clone", "", [0], new()));
            }
            case "_chunk_cat":
                inputs = [inputs[0], Float([2, 2], [7, 8, 9, 10])];
                return Make([2, 2, 3], [1, 2, 7, 3, 0, 8, 4, 5, 9, 6, 0, 10],
                    new(new AtenInteger("dim", 1), new AtenInteger("num_chunks", 2)),
                    new("expand_copy", "", [0], new(new AtenIntegers("size", [2, 2, 3]))));
            case "block_diag":
                inputs = [inputs[0], Float([2], [7, 8])];
                return Make([3, 5], [1, 2, 3, 0, 0, 4, 5, 6, 0, 0, 0, 0, 0, 7, 8], new(),
                    new("constant_pad_nd", "", [0], new(new AtenIntegers("pad", [0, 2, 0, 1]))));
            case "stack" or "_stack":
                inputs = [inputs[0], Float([2, 3], [7, 8, 9, 10, 11, 12])];
                return Make([2, 2, 3], [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], new(),
                    new("expand_copy", "", [0], new(new AtenIntegers("size", [2, 2, 3]))));
            case "roll":
                return Make([2, 3], [6, 4, 5, 3, 1, 2], new(new AtenIntegers("shifts", [-1, 1]),
                    new AtenIntegers("dims", [0, 1])));
            case "rot90":
                return Make([3, 2], [3, 6, 2, 5, 1, 4], new(new AtenInteger("k", 1)));
            case "reflection_pad1d_backward" or "reflection_pad2d_backward" or "reflection_pad3d_backward" or
                "replication_pad1d_backward" or "replication_pad2d_backward" or "replication_pad3d_backward":
            {
                int axes = schema.Name[..^"_backward".Length][^2] - '0';
                int[] shape = [.. Enumerable.Repeat(1, axes), 3];
                int[] padded = [.. Enumerable.Repeat(1, axes), 5];
                inputs = [Float(padded, [1, 2, 3, 4, 5]), Float(shape, [-1, -3, -5])];
                bool reflect = schema.Name.StartsWith("reflection", StringComparison.Ordinal);
                var margins = new AtenIntegers("padding", [1, 1, .. Enumerable.Repeat(0L, 2 * axes - 2)]);
                return Make(shape, reflect ? [2, 9, 4] : [3, 3, 9], new(margins), new("clone", "", [1], new()));
            }
            case "nll_loss" or "nll_loss2d" or "nll_loss_backward" or "nll_loss2d_backward":
            {
                bool image = schema.Name.Contains("2d", StringComparison.Ordinal);
                var scores = Float(image ? [1, 2, 1, 2] : [2, 2], [-1, -2, -3, -4]);
                var targets = new FxTensor(FxElementType.Int64, image ? [1, 1, 2] : [2],
                    MemoryMarshal.AsBytes(new long[] { 1, -100 }.AsSpan()).ToArray());
                inputs = [scores, targets, Float([2], [1, 2])];
                if (schema.Name.EndsWith("_backward", StringComparison.Ordinal))
                {
                    inputs = [Float([], [1]), .. inputs, Float([], [2])];
                    return Make(scores.Shape, image ? [0, 0, -1, 0] : [0, -1, 0, 0],
                        new(new AtenInteger("reduction", 1), new AtenInteger("ignore_index", -100)),
                        new("clone", "", [1], new()));
                }
                return Make(targets.Shape, image ? [6, 0] : [4, 0],
                    new(new AtenInteger("reduction", 0), new AtenInteger("ignore_index", -100)),
                    new("select_copy", "int", [0], new(dim, new AtenInteger("index", 0))));
            }
            case "affine_grid_generator":
                inputs = [Float([1, 2, 3], [1, 0, 0, 0, 1, 0])];
                return Make([1, 1, 3, 2], [-1, 0, 0, 0, 1, 0], new(new AtenIntegers("size", [1, 1, 1, 3]),
                    new AtenFlag("align_corners", true)));
            case "grid_sampler_2d" or "grid_sampler_3d":
            {
                bool volume = schema.Name == "grid_sampler_3d";
                int[] image = volume ? [1, 1, 2, 1, 2] : [1, 1, 2, 2];
                inputs = [Float(image, [2, 4, 6, 8]), volume
                    ? Float([1, 2, 1, 2, 3], [-1, 0, -1, 1, 0, 1, 0, 0, 0, 1, 0, -1])
                    : Float([1, 2, 2, 2], [-1, -1, 1, 1, 0, 0, 1, -1])];
                return Make(image, [2, 8, 5, 4], new(new AtenInteger("interpolation_mode", 0),
                    new AtenInteger("padding_mode", 1), new AtenFlag("align_corners", true)));
            }
            case "im2col" or "col2im":
            {
                bool fold = schema.Name == "col2im";
                int[] image = [1, 1, 2, 4], patches = [1, 4, 2];
                inputs = [Float(fold ? patches : image, [1, 2, 3, 4, 5, 6, 7, 8])];
                var args = new List<AtenArgument> { new AtenIntegers("kernel_size", [2, 2]),
                    new AtenIntegers("dilation", [1, 1]), new AtenIntegers("padding", [0, 0]),
                    new AtenIntegers("stride", [2, 2]) };
                if (fold) args.Add(new AtenIntegers("output_size", [2, 4]));
                return Make(fold ? image : patches, [1, 3, 2, 4, 5, 7, 6, 8], new([.. args]));
            }
            case "unfold_copy":
                return Make([1, 3, 2], [1, 4, 2, 5, 3, 6], new(new AtenInteger("dimension", 0),
                    new AtenInteger("size", 2), new AtenInteger("step", 1)));
            case "unfold_backward":
                return Make([6], [1, 2, 7, 5, 6, 0], new(new AtenIntegers("input_sizes", [6]), new AtenInteger("dim", 0),
                    new AtenInteger("size", 3), new AtenInteger("step", 2)));
            case "diag" or "diagonal_copy":
                return Make([2], [2, 6], new(new AtenInteger(schema.Name == "diag" ? "diagonal" : "offset", 1)),
                    new("select_copy", "int", [0], new(dim, new AtenInteger("index", 0))));
            case "select_scatter":
                inputs = [inputs[0], Float([2], [20, 12])];
                return Make([2, 3], [1, 2, 20, 4, 5, 12], new(dim, new AtenInteger("index", -1)));
            case "slice_scatter":
                inputs = [inputs[0], Float([2, 2], [10, 11, 12, 13])];
                return Make([2, 3], [10, 2, 11, 12, 5, 13], new(dim, new AtenInteger("step", 2)));
            case "select_backward":
                inputs = [Float([3], [20, 12, 14])];
                return Make([2, 3], [0, 0, 0, 20, 12, 14], new(new AtenIntegers("input_sizes", [2, 3]),
                    new AtenInteger("dim", 0), new AtenInteger("index", -1)),
                    new("expand_copy", "", [0], new(new AtenIntegers("size", [2, 3]))));
            case "slice_backward":
                inputs = [Float([2, 1], [20, 12])];
                return Make([2, 3], [0, 20, 0, 0, 12, 0], new(new AtenIntegers("input_sizes", [2, 3]),
                    dim, new AtenInteger("start", 1), new AtenInteger("end", 2), new AtenInteger("step", 1)),
                    new("expand_copy", "", [0], new(new AtenIntegers("size", [2, 3]))));
            case "diagonal_scatter":
                inputs = [inputs[0], Float([2], [10, 11])];
                return Make([2, 3], [1, 10, 3, 4, 5, 11], new(new AtenInteger("offset", 1)));
            case "diag_embed" or "diagonal_backward":
                inputs = [Float([1], [3])];
                return Make([2, 2], [0, 0, 3, 0], schema.Name == "diag_embed" ? new(new AtenInteger("offset", -1)) :
                    new(new AtenIntegers("input_sizes", [2, 2]), new AtenInteger("offset", -1),
                        new AtenInteger("dim1", 0), new AtenInteger("dim2", 1)),
                    new("expand_copy", "", [0], new(new AtenIntegers("size", [2, 2]))));
            case "matrix_power" or "linalg_matrix_power":
                inputs = [Float([2, 2], [1, 2, 3, 4])];
                return Make([2, 2], [37, 54, 81, 118], new(new AtenInteger("n", 3)));
            case "linalg_det":
            case "trace":
                inputs = [Float([1, 1], [4])];
                return Make([], [4], new(), new("view_copy", "", [0], new(new AtenIntegers("size", []))));
            case "glu" or "glu_backward" or "glu_jvp":
            {
                var sample = Float([2, 4], [2, 4, 0, 0, 6, 8, 0, 0]);
                var seed = Float([2, 2], [1, 2, 3, 4]);
                if (schema.Name == "glu")
                {
                    inputs = [sample];
                    return Make([2, 2], [1, 2, 3, 4], new(dim), slice);
                }
                if (schema.Name == "glu_backward")
                {
                    inputs = [seed, sample];
                    return Make([2, 4], [.5f, 1, .5f, 2, 1.5f, 2, 4.5f, 8], new(dim),
                        new("clone", "", [1], new()));
                }
                var direction = Float([2, 4], [1, 2, 2, -2, 3, 4, .25f, -.25f]);
                inputs = [seed, sample, direction];
                return Make([2, 2], [1.5f, -1, 1.875f, 1.5f], new(dim), new("clone", "", [0], new()));
            }
            case "_neg_view_copy":
                return Make([2, 3], [.. data.Select(x => -x)]);
            case "new_ones":
                return Make([2, 3], [1, 1, 1, 1, 1, 1], new(new AtenIntegers("size", [2, 3])));
            case "new_zeros":
                return Make([2, 3], new float[6], new(new AtenIntegers("size", [2, 3])));
            case "new_full":
                return Make([2, 3], [-3, -3, -3, -3, -3, -3],
                    new(new AtenIntegers("size", [2, 3]), new AtenInteger("fill_value", -3)));
            case "full_like":
                return Make([2, 3], [-3, -3, -3, -3, -3, -3], new(new AtenInteger("fill_value", -3)));
            case "ones_like":
                return Make([2, 3], [1, 1, 1, 1, 1, 1]);
            case "zeros_like":
                return Make([2, 3], new float[6]);
            case "detach_copy" or "lift_fresh_copy" or "_to_copy" or "alias_copy" or "clone":
                return Make([2, 3], data);
            case "view_copy" or "_unsafe_view":
                return Make([3, 2], data, new(size));
            case "as_strided_copy" or "_reshape_alias_copy":
                return Make([3, 2], data, new(size, stride));
            case "t_copy" or "transpose_copy" or "permute_copy":
                return Make([3, 2], [1, 4, 2, 5, 3, 6], schema.Name switch
                {
                    "transpose_copy" => new(new AtenInteger("dim0", 0), new AtenInteger("dim1", 1)),
                    "permute_copy" => new(new AtenIntegers("dims", [-1, 0])),
                    _ => new()
                });
            case "flip":
                return Make([2, 3], [6, 5, 4, 3, 2, 1], new(new AtenIntegers("dims", [-1, 0])));
            case "squeeze_copy":
                inputs = [Float([1, 2, 1, 3], data)];
                return pure.Overload switch
                {
                    "dim" => Make([1, 2, 3], data, new(new AtenInteger("dim", 2))),
                    "dims" => Make([2, 3], data, new(new AtenIntegers("dim", [0, -2]))),
                    _ => Make([2, 3], data)
                };
            case "unsqueeze_copy":
                return Make([2, 1, 3], data, new(dim));
            case "expand_copy" or "repeat":
            {
                inputs = [Float([1, 3], [1, 2, 3])];
                var expand = new AtenArguments(new AtenIntegers("size", [2, 3]));
                return Make([2, 3], [1, 2, 3, 1, 2, 3],
                    schema.Name == "repeat" ? new(new AtenIntegers("repeats", [2, 1])) : expand,
                    new("expand_copy", "", [0], expand));
            }
            case "select_copy":
                return Make([2], [3, 6], new(dim, new AtenInteger("index", -1)),
                    new("select_copy", "int", [0], new(dim, new AtenInteger("index", 0))));
            case "narrow_copy":
                return Make([2, 2], [2, 3, 5, 6], new(dim, new AtenInteger("start", 1), new AtenInteger("length", 2)), slice);
            case "slice_copy":
                return Make([2, 2], [1, 3, 4, 6], new(dim, new AtenInteger("step", 2)), slice);
            case "gather" or "take_along_dim" or "index_select":
            {
                bool select = schema.Name == "index_select";
                long[] indices = select ? [2, 0] : [2, 0, 1, 2];
                inputs = [inputs[0], new(FxElementType.Int64, select ? [2] : [2, 2], MemoryMarshal.AsBytes(indices.AsSpan()).ToArray())];
                return Make([2, 2], select ? [3, 1, 6, 4] : [3, 1, 5, 6], new(dim), slice);
            }
            case "where":
                inputs = [new(FxElementType.Bool, [2, 3], [0, 1, 0, 1, 0, 1]), inputs[0], Float([2, 3], [7, 8, 9, 10, 11, 12])];
                return Make([2, 3], [7, 2, 9, 4, 11, 6], new(), new("clone", "", [1], new()));
            case "cat" or "concat" or "concatenate" or "column_stack" or "dstack" or "hstack" or "row_stack" or "vstack":
            {
                int axis = schema.Name switch { "row_stack" or "vstack" => 0, "dstack" => 2, _ => 1 };
                int[] shape = axis == 2 ? [2, 2, 1] : [2, 2];
                inputs = [Float(shape, [1, 2, 3, 4]), Float(shape, [5, 6, 7, 8])];
                var attributes = new AtenArguments(new AtenInteger("dim", axis));
                int[] output = axis switch { 0 => [4, 2], 1 => [2, 4], _ => [2, 2, 2] };
                float[] expected = axis switch
                {
                    0 => [1, 2, 3, 4, 5, 6, 7, 8],
                    1 => [1, 2, 5, 6, 3, 4, 7, 8],
                    _ => [1, 5, 2, 6, 3, 7, 4, 8]
                };
                return Make(output, expected, schema.Name is "cat" or "concat" or "concatenate" ? attributes : new(),
                    new("cat", "", [1, 0], attributes));
            }
            case "argsort":
            {
                var previous = new FxAtenCall("argsort", "stable", [0], new(new AtenFlag("stable", true)));
                var write = new FxAtenCall("argsort", "stable_out", [0, 1], new(new AtenFlag("stable", true),
                    new AtenInteger("dim", -1), new AtenFlag("descending", true)));
                long[] indices = [1, 2, 0, 0, 2, 1];
                return new([Float([2, 3], [2, 3, 3, float.NaN, -4, 1])], previous, write,
                    new(FxElementType.Int64, [2, 3], MemoryMarshal.AsBytes(indices.AsSpan()).ToArray()));
            }
            case "isinf" or "isnan" or "isposinf" or "isneginf":
            {
                var input = Float([2, 3], [float.NaN, float.NegativeInfinity, -1, 0, 1, float.PositiveInfinity]);
                var previous = new FxAtenCall(schema.Name == "isposinf" ? "isneginf" : "isposinf", "", [0], new());
                byte[] expected = schema.Name switch
                {
                    "isinf" => [0, 1, 0, 0, 0, 1],
                    "isnan" => [1, 0, 0, 0, 0, 0],
                    "isposinf" => [0, 0, 0, 0, 0, 1],
                    _ => [0, 1, 0, 0, 0, 0]
                };
                return new([input], previous, new(schema.Name, schema.Overload, [0, 1], new()),
                    new(FxElementType.Bool, [2, 3], expected));
            }
            case "conj_physical" or "_conj_physical":
                return Make([2, 3], data);
            case "isin":
            {
                var previous = new FxAtenCall("isposinf", "", [0], new());
                if (schema.Overload == "Scalar_Tensor_out")
                    return new([Float([], [3])], previous,
                        new(schema.Name, schema.Overload, [0, 1], new(new AtenInteger("element", 3))),
                        new(FxElementType.Bool, [], [1]));
                if (schema.Overload == "Tensor_Scalar_out")
                    return new(inputs, previous, new(schema.Name, schema.Overload, [0, 1],
                        new(new AtenInteger("test_element", 4), new AtenFlag("invert", true))),
                        new(FxElementType.Bool, [2, 3], [1, 1, 1, 0, 1, 1]));
                return new([inputs[0], Float([3], [1, 3, 5])], previous, new(schema.Name, schema.Overload, [0, 1, 2], new()),
                    new(FxElementType.Bool, [2, 3], [1, 0, 1, 0, 1, 0]));
            }
            case "embedding_dense_backward":
                inputs = [inputs[0], new(FxElementType.Int64, [2], MemoryMarshal.AsBytes(new long[] { 1, 1 }.AsSpan()).ToArray())];
                return Make([2, 3], [0, 0, 0, 2.5f, 3.5f, 4.5f], new(new AtenInteger("num_weights", 2),
                    new AtenInteger("padding_idx", 0), new AtenFlag("scale_grad_by_freq", true)),
                    new("clone", "", [0], new()));
            case "embedding":
                inputs = [inputs[0], new(FxElementType.Int64, [2], MemoryMarshal.AsBytes(new long[] { 1, 0 }.AsSpan()).ToArray())];
                return Make([2, 3], [4, 5, 6, 1, 2, 3], new(), new("clone", "", [0], new()));
            case "outer" or "ger":
                inputs = [Float([2], [-2, 3]), Float([3], [4, .5f, 6])];
                return Make([2, 3], [-8, -1, -12, 12, 1.5f, 18], new(),
                    new("expand_copy", "", [1], new(new AtenIntegers("size", [2, 3]))));
            case "mv" or "amin" or "amax":
            {
                var previous = new FxAtenCall("select_copy", "int", [0], new(dim, new AtenInteger("index", 0)));
                if (schema.Name != "mv")
                    return Make([2], schema.Name == "amin" ? [1, 4] : [3, 6], new(new AtenIntegers("dim", [-1])), previous);
                inputs = [inputs[0], Float([3], [2, 3, 4])];
                return Make([2], [20, 47], new(), previous);
            }
            case "dot" or "vdot" or "inner" or "linalg_vecdot" or "max" or "min":
            {
                var previous = new FxAtenCall("select_copy", "int", [0],
                    new(new AtenInteger("dim", 0), new AtenInteger("index", 0)));
                inputs = [Float([3], [2, -4, 8])];
                if (schema.Name is "max" or "min")
                    return Make([], schema.Name == "max" ? [8] : [-4], new(), previous);
                inputs = [inputs[0], Float([3], [3, 0, -1])];
                return Make([], [-2], new(), previous);
            }
            default:
                return Image(schema);
        }

        Case Make(int[] shape, float[] expected, AtenArguments? attributes = null, FxAtenCall? previous = null)
        {
            var allocation = previous ?? new FxAtenCall("view_copy", "", [0],
                new(new AtenIntegers("size", Array.ConvertAll(shape, d => (long)d))));
            var write = new FxAtenCall(schema.Name, schema.Overload, [.. Enumerable.Range(0, inputs.Length + 1)],
                attributes ?? new());
            return new(inputs, allocation, write, Float(shape, expected));
        }
    }

    private static FxStep Call(FxAtenCall op) => new(FxOp.Aten, op.Slots[0], Call: op);
    private static FxStep Clone(int slot) => Call(new("clone", "", [slot], new()));
    private static FxTensor Float(int[] shape, float[] data) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
}
