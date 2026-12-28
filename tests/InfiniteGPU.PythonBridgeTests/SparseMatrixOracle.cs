using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class SparseMatrixOracle
{
    internal const int Count = 172;
    internal const int Destinations = 54;
    internal const int Mutations = 5;

    internal static bool Includes(LibrarySchema schema) =>
        schema.Name is not ("_sparse_mm_reduce_impl" or "_sparse_mm_reduce_impl_backward") &&
        (AtenOperations.IsSparseConstructor(schema) || AtenOperations.IsSparseConsumer(schema) || AtenOperations.IsRagged(schema));

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = Create(schema);
        if (AtenOperations.IsComponentView(schema))
        {
            var exposed = sample.Program with { Outputs = [sample.Inputs.Length + 1] };
            try
            {
                _ = FxBinding.ForExecution(exposed, sample.Inputs, 1 << 20, false, default);
                throw new InvalidDataException("A borrowed sparse component escaped without a copy.");
            }
            catch (NotSupportedException) { }
        }
        if (schema.WritesState && (AtenOperations.OwnsSparseResult(schema) || AtenOperations.OwnsBatchResult(schema) ||
            AtenOperations.IsSparseMutation(schema) || schema.Name == "to_padded_tensor"))
        {
            int destination = schema.Name == "to_padded_tensor" || AtenOperations.IsSparseMutation(schema) ? sample.Inputs.Length :
                sample.Inputs.Length + sample.Program.Steps.Count - 3;
            var exposed = sample.Program with { Outputs = [destination, sample.Program.Outputs[0]] };
            try
            {
                _ = FxBinding.ForExecution(exposed, sample.Inputs, 1 << 20, false, default);
                throw new InvalidDataException("A sparse writer was allowed to reuse an observable destination.");
            }
            catch (NotSupportedException) { }
        }
        var binding = FxBinding.ForExecution(sample.Program, sample.Inputs, 1 << 20, false, default);
        CheckContracts(binding, schema);
        var actual = new FxRegionExecutor(runtime, default, 1 << 20).Execute(sample.Program, sample.Inputs, default);
        if (actual.Count != 1 || !Matches(schema, actual[0], sample.Expected))
            throw new InvalidDataException("A sparse projection differs from its dense reference.");
        if (AtenOperations.IsStoredComponent(schema) && actual[0].Type == FxElementType.Int64)
        {
            var forged = (byte[])actual[0].Data.Clone();
            forged[0] ^= 1;
            try
            {
                binding.ValidateOutputs([new(FxElementType.Int64, actual[0].Shape, forged)]);
            }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("A modified sparse index reached the caller.");
        }
    }

    private static void CheckContracts(FxBinding binding, LibrarySchema schema)
    {
        var steps = binding.Program.Steps;
        if (AtenOperations.IsRagged(schema))
        {
            if (AtenOperations.IsJagged(schema))
            {
                int port = schema.Name switch
                {
                    "_nested_get_jagged_dummy" => 0,
                    "_nested_from_padded_tensor" or "_nested_view_from_jagged" or "_nested_view_from_jagged_copy" => 1,
                    _ => 2
                };
                bool extra = schema is { Name: "_nested_get_values_copy", WritesState: true } or { Name: "_nested_get_values" };
                if (steps.Length != (extra ? 4 : 3) ||
                    !ReferenceEquals(steps[port].Contract?.Schema, schema) ||
                    steps[0].Operation is not RaggedBatch { Action: RaggedAction.JaggedAnchor } anchor ||
                    steps[1].Operation is not RaggedBatch { AssemblesJagged: true } view || !view.Consumes(anchor) ||
                    steps[2].Operation is not RaggedBatch terminal || !terminal.Consumes(view))
                    throw new InvalidDataException("A jagged batch lost an anchor, view or projection.");
                return;
            }
            if (schema.Name == "_nested_sum_backward")
            {
                if (steps.Length != 4 || steps[0].Operation is not RaggedBatch upstream ||
                    steps[1].Operation is not RaggedBatch original || steps[2].Operation is not RaggedBatch sum ||
                    !ReferenceEquals(steps[2].Contract?.Schema, schema) || !sum.AcceptsGradient(upstream) ||
                    !sum.Consumes(original) || steps[3].Operation is not RaggedBatch output || !output.Consumes(sum))
                    throw new InvalidDataException("A nested sum gradient lost a producer.");
                return;
            }
            int position = AtenOperations.IsBatchSource(schema) ? 0 : 1;
            bool project = AtenOperations.IsBatchTransform(schema);
            if (steps.Length != (project || schema.WritesState && AtenOperations.IsBatchProjection(schema) ? 3 : 2) ||
                !ReferenceEquals(steps[position].Contract?.Schema, schema) ||
                steps[0].Operation is not RaggedBatch { IsSource: true } packed ||
                steps[1].Operation is not RaggedBatch next || !next.Consumes(packed) ||
                project && (steps[2].Operation is not RaggedBatch sink || !sink.Consumes(next)))
                throw new InvalidDataException("A nested batch lost its construction or projection.");
            return;
        }
        int target = AtenOperations.SparseInputs(schema);
        if (target > 1)
        {
            if (steps.Length != target + 2 || !ReferenceEquals(steps[target].Contract?.Schema, schema) ||
                steps[target].Operation is not SparseMatrix group || group.RecordInputs != target ||
                steps[^1].Operation is not SparseMatrix { Action: SparseAction.Dense } dense || !dense.Consumes(group))
                throw new InvalidDataException("A sparse contraction lost its contract or its projection.");
            for (int i = 0; i < target; ++i)
                if (steps[i].Operation is not SparseMatrix { IsSource: true } matrix || !group.Consumes(matrix, i))
                    throw new InvalidDataException("A sparse contraction lost an input matrix.");
            return;
        }
        bool transform = AtenOperations.IsSparseTransform(schema);
        if (steps.Length != (schema.WritesState && !AtenOperations.OwnsSparseResult(schema) ||
            AtenOperations.IsComponentView(schema) || transform ? 3 : 2) ||
            !ReferenceEquals(steps[target].Contract?.Schema, schema) ||
            steps[0].Operation is not SparseMatrix { IsSource: true } producer ||
            steps[1].Operation is not SparseMatrix consumer || !consumer.Consumes(producer) ||
            transform && (steps[2].Operation is not SparseMatrix { Action: SparseAction.Dense } projection ||
                !projection.Consumes(consumer)))
            throw new InvalidDataException("A sparse matrix lost its constructor or projection contract.");
    }

    private static bool Equal(FxTensor x, FxTensor y) => x.Type == y.Type &&
        x.Shape.AsSpan().SequenceEqual(y.Shape) && x.Data.AsSpan().SequenceEqual(y.Data);

    private static bool Matches(LibrarySchema schema, FxTensor x, FxTensor y)
    {
        if (schema.Name == "_spsolve")
        {
            if (x.Type != FxElementType.Float32 || x.Shape is not [3] || x.Data.Length != 12) return false;
            var v = MemoryMarshal.Cast<byte, float>(x.Data.AsSpan());
            return MathF.Abs(2 * v[1] + v[2] - 3) <= 1e-6f && MathF.Abs(v[0] - v[1] - 1) <= 1e-6f &&
                MathF.Abs(2 * v[0] + v[1] + v[2] - 7) <= 1e-6f &&
                MathF.Abs(v[0] - 3) <= 1e-6f && MathF.Abs(v[1] - 2) <= 1e-6f && MathF.Abs(v[2] + 1) <= 1e-6f;
        }
        if (schema.Name is not ("_sparse_softmax" or "_sparse_log_softmax" or "_sparse_softmax_backward_data" or
            "_sparse_log_softmax_backward_data")) return Equal(x, y);
        if (x.Type != FxElementType.Float32 || x.Type != y.Type || x.Data.Length != y.Data.Length ||
            !x.Shape.AsSpan().SequenceEqual(y.Shape)) return false;
        var actual = MemoryMarshal.Cast<byte, float>(x.Data.AsSpan());
        var expected = MemoryMarshal.Cast<byte, float>(y.Data.AsSpan());
        for (int i = 0; i < actual.Length; ++i)
            if (!float.IsFinite(actual[i]) || MathF.Abs(actual[i] - expected[i]) > 1e-6f)
                return false;
        return true;
    }

    private sealed record Example(FxTensor[] Inputs, FxRegion Program, FxTensor Expected);

    private static Example Create(LibrarySchema schema)
    {
        if (AtenOperations.IsStoredComponent(schema)) return ComponentExample(schema);
        if (schema.Name == "_spsolve")
        {
            static FxTensor Vector(params float[] values) =>
                new(FxElementType.Float32, [values.Length], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
            static FxTensor Index(params long[] indices) =>
                new(FxElementType.Int64, [indices.Length], MemoryMarshal.AsBytes(indices.AsSpan()).ToArray());
            return new([Index(0, 2, 4, 7), Index(1, 2, 0, 1, 0, 1, 2), Vector(2, 1, 1, -1, 2, 1, 1), Vector(3, 1, 7)],
                new(0, 4, [
                    new(FxOp.Aten, 0, Call: new("sparse_csr_tensor", "crow_col_value_size", [0, 1, 2],
                        new(new AtenIntegers("size", [3, 3])))),
                    new(FxOp.Aten, 4, Call: new("_spsolve", "", [4, 3], new()))
                ], [5]), Vector(3, 2, -1));
        }
        if (AtenOperations.IsEmptyCoo(schema) || AtenOperations.IsCooDestination(schema)) return AllocateCoo(schema);
        if (AtenOperations.IsSparseMutation(schema)) return LocalSparseWrite(schema);
        if (schema is { Name: "_nested_view_from_jagged_copy", WritesState: true })
            return BatchExample(schema);
        if (schema.WritesState && (AtenOperations.OwnsSparseResult(schema) || AtenOperations.OwnsBatchResult(schema)))
            return WithSparseDestination(schema);
        if (AtenOperations.IsRagged(schema)) return BatchExample(schema);
        if (AtenOperations.SparseInputs(schema) > 1) return GroupExample(schema);
        bool build = AtenOperations.IsSparseConstructor(schema);
        bool reduce = schema is { Name: "_sparse_mm", Overload: "reduce" };
        bool csr = reduce || schema.Name is "_sparse_csr_sum" or "_sparse_csr_prod" or "sparse_sampled_addmm";
        var constructor = build ? schema : (csr ?
            AtenOperations.Resolve("sparse_csr_tensor", "crow_col_value_size") :
            AtenOperations.Resolve("sparse_coo_tensor", "indices_size"))!;
        var projection = build ? AtenOperations.Resolve("to_dense", "")! : schema;
        var storage = constructor.Name switch
        {
            "to_sparse" or "_to_sparse" => "sparse_coo",
            "to_sparse_bsr" or "_to_sparse_bsr" => "sparse_bsr",
            "to_sparse_bsc" or "_to_sparse_bsc" => "sparse_bsc",
            "to_sparse_csc" or "_to_sparse_csc" => "sparse_csc",
            "sparse_csc_tensor" or "_sparse_csc_tensor_unsafe" => "sparse_csc",
            "sparse_bsr_tensor" or "_sparse_bsr_tensor_unsafe" => "sparse_bsr",
            "sparse_bsc_tensor" or "_sparse_bsc_tensor_unsafe" => "sparse_bsc",
            "sparse_coo_tensor" or "_sparse_coo_tensor_unsafe" or "_sparse_coo_tensor_with_dims_and_tensors" => "sparse_coo",
            _ => "sparse_csr"
        };
        bool block = storage is "sparse_bsr" or "sparse_bsc";
        var options = new List<AtenArgument> { new AtenIntegers("size", block ? [4, 6] : [3, 4]),
            new AtenText("layout", storage), new AtenType("dtype", ScalarType.Float32) };
        if (AtenOperations.InfersSparseSize(constructor)) options.RemoveAt(0);
        if (constructor.Name == "_sparse_coo_tensor_with_dims_and_tensors")
        {
            options.Add(new AtenInteger("sparse_dim", 2));
            options.Add(new AtenInteger("dense_dim", 0));
        }

        static FxTensor F(int[] dimensions, params float[] values) =>
            new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static FxTensor I(int[] dimensions, params long[] values) =>
            new(FxElementType.Int64, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

        var tensors = new List<FxTensor>();
        if (schema.Name is "_gather_sparse_backward" or "embedding_sparse_backward" or "_embedding_bag_sparse_backward")
        {
            FxTensor reference;
            if (schema.Name == "_gather_sparse_backward")
            {
                tensors = [F([2, 4], 4, 3, 2, 1, 0, 3, 9, 2), I([2, 3], 0, 2, 2, 0, 1, 1),
                    F([2, 3], 1, 2, 3, 4, 5, 6)];
                options = [new AtenInteger("dim", 1)];
                reference = F([2, 4], 1, 0, 5, 0, 4, 11, 0, 0);
            }
            else
            {
                options = [new AtenInteger("num_weights", 4), new AtenInteger("padding_idx", -1),
                    new AtenFlag("scale_grad_by_freq", false)];
                if (schema.Name == "embedding_sparse_backward")
                {
                    tensors = [F([3, 2], 1, 2, 3, 4, 5, 6), I([3], 1, 2, 1)];
                    reference = F([4, 2], 0, 0, 6, 8, 3, 4, 0, 0);
                }
                else
                {
                    options.Add(new AtenInteger("mode", 1));
                    tensors = [F([2, 2], 4, 6, 4, 8), I([3], 1, 2, 1), I([2], 0, 2),
                        I([3], 0, 0, 1), I([2], 2, 1)];
                    reference = F([4, 2], 0, 0, 6, 11, 2, 3, 0, 0);
                }
            }
            int value = tensors.Count;
            return new([.. tensors], new(0, value,
                [new(FxOp.Aten, 0, Call: new(schema.Name, "", [.. Enumerable.Range(0, value)], new([.. options]))),
                 new(FxOp.Aten, value, Call: new("to_dense", "", [value], new()))], [value + 1]), reference);
        }
        bool broadcast = schema.Name is "_sparse_broadcast_to" or "_sparse_broadcast_to_copy";
        if (constructor.Name == "_spdiags")
        {
            options = [new AtenIntegers("shape", [3, 4])];
            tensors.AddRange([F([2, 4], 1, -3, 8, 2, 2, 4, 5, 6), I([2], -1, 1)]);
        }
        else if (broadcast)
        {
            options[0] = new AtenIntegers("size", [1, 4]);
            tensors.AddRange([I([2, 2], 0, 0, 0, 3), F([2], 1, 2)]);
        }
        else if (schema.Name is "_coalesce" or "coalesce")
        {
            options.Add(new AtenFlag("is_coalesced", false));
            tensors.AddRange([I([2, 4], 0, 0, 0, 2, 0, 3, 3, 1), F([4], 1, 1.5f, .5f, -4)]);
        }
        else if (storage == "sparse_coo")
        {
            options.Add(new AtenFlag("is_coalesced", !build));
            if (build)
                tensors.AddRange([I([2, 4], 0, 2, 0, 0, 3, 1, 0, 3), F([4], 1.5f, -4, 1, .5f)]);
            else
                tensors.AddRange([I([2, 3], 0, 0, 2, 0, 3, 1), F([3], 1, 2, -4)]);
        }
        else if (block)
        {
            tensors.AddRange([I([3], 0, 1, 2), I([2], 1, 0), storage == "sparse_bsr"
                ? F([2, 2, 3], 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12)
                : F([2, 2, 3], 7, 8, 9, 10, 11, 12, 1, 2, 3, 4, 5, 6)]);
        }
        else if (storage == "sparse_csc")
            tensors.AddRange([I([5], 0, 1, 2, 2, 3), I([3], 0, 2, 0), F([3], 1, -4, 2)]);
        else tensors.AddRange([I([4], 0, 2, 2, 3), I([3], 0, 3, 1), F([3], 1, 2, -4)]);

        int arity = tensors.Count;
        var expected = block ? F([4, 6], 0, 0, 0, 1, 2, 3, 0, 0, 0, 4, 5, 6,
            7, 8, 9, 0, 0, 0, 10, 11, 12, 0, 0, 0) : F([3, 4], 1, 0, 0, 2, 0, 0, 0, 0, 0, -4, 0, 0);
        if (constructor.Name == "_spdiags") expected = F([3, 4], 0, 4, 0, 0, 1, 0, 5, 0, 0, -3, 0, 6);
        if (constructor.Inputs.Length == 1)
        {
            options.Clear();
            if (constructor.Overload == "sparse_dim") options.Add(new AtenInteger("sparse_dim", 2));
            if (block) options.Add(new AtenIntegers("blocksize", [2, 3]));
            tensors = [expected];
            arity = 1;
        }
        var attributes = new List<AtenArgument>();
        bool add = projection.Name == "_sparse_addmm";
        bool product = add || projection.Name is "_sparse_mm" or "smm" or "hspmm";
        bool matrixSecond = projection.Name is "sparse_mask" or "to_dense_backward" or "_sparse_sum_backward";
        bool sampled = projection.Name == "sparse_sampled_addmm";
        if (projection.Name is "sparse_mask" or "to_dense_backward")
        {
            tensors.Add(F([3, 4], 7, 6, 5, 4, 3, 2, 1, 0, -1, -2, -3, -4));
            expected = F([3, 4], 7, 0, 0, 4, 0, 0, 0, 0, 0, -2, 0, 0);
        }
        if (projection.Name == "_sparse_sum_backward")
        {
            tensors.Add(F([], -3));
            attributes.Add(new AtenIntegers("dim", [0, 1]));
            expected = F([3, 4], -3, 0, 0, -3, 0, 0, 0, 0, 0, -3, 0, 0);
        }
        if (sampled)
        {
            tensors.Add(F([3, 2], 1, 2, 3, 4, 5, 6));
            tensors.Add(F([2, 4], 2, 4, 6, 8, 1, 3, 5, 7));
            attributes.Add(new AtenNumber("alpha", .5));
            attributes.Add(new AtenNumber("beta", 2));
            expected = F([3, 4], 4, 0, 0, 15, 0, 0, 0, 0, 0, 11, 0, 0);
        }
        if (projection.Name is "_sparse_csr_sum" or "_sparse_csr_prod")
        {
            attributes.Add(new AtenIntegers("dim", [1]));
            attributes.Add(new AtenFlag("keepdim", true));
            expected = F([3, 1], projection.Name == "_sparse_csr_sum" ? 3 : 2, 0, -4);
        }
        if (projection.Name is "sparse_resize" or "sparse_resize_and_clear")
        {
            attributes.AddRange([new AtenIntegers("size", [4, 5]),
                new AtenInteger("sparse_dim", 2), new AtenInteger("dense_dim", 0)]);
            expected = projection.Name == "sparse_resize_and_clear"
                ? F([4, 5], new float[20])
                : F([4, 5], 1, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, -4, 0, 0, 0, 0, 0, 0, 0, 0);
        }
        if (broadcast)
        {
            attributes.Add(new AtenIntegers("size", [3, 4]));
            expected = F([3, 4], 1, 0, 0, 2, 1, 0, 0, 2, 1, 0, 0, 2);
        }
        if (projection.Name == "_coalesced") attributes.Add(new AtenFlag("coalesced", false));
        if (projection.Name is "_sparse_softmax" or "_sparse_log_softmax")
        {
            attributes.Add(new AtenInteger("dim", 1));
            if (projection.Overload == "") attributes.Add(new AtenFlag("half_to_float", false));
            expected = projection.Name == "_sparse_softmax"
                ? F([3, 4], .26894142f, 0, 0, .73105858f, 0, 0, 0, 0, 0, 1, 0, 0)
                : F([3, 4], -1.31326169f, 0, 0, -.31326169f, 0, 0, 0, 0, 0, 0, 0, 0);
        }
        if (projection.Name == "native_norm")
        {
            expected = F([], 7);
            attributes.Add(new AtenInteger("p", 1));
            if (projection.Overload.StartsWith("ScalarOpt", StringComparison.Ordinal))
                attributes.AddRange([new AtenIntegers("dim", [1, 0]), new AtenFlag("keepdim", false), new AtenNone("dtype")]);
        }
        if (projection.Name == "_sparse_sum")
        {
            expected = F([], -1);
            if (projection.Overload.StartsWith("dim", StringComparison.Ordinal))
                attributes.Add(new AtenIntegers("dim", [1, 0]));
            if (projection.Overload.EndsWith("dtype", StringComparison.Ordinal))
                attributes.Add(new AtenType("dtype", ScalarType.Float32));
        }
        if (product)
        {
            tensors.Add(F([4, 2], 1, 2, 3, 4, 5, 6, 7, 8));
            expected = reduce ? F([3, 2], 7.5f, 9, 0, 0, -12, -16) : F([3, 2], 15, 18, 0, 0, -12, -16);
            if (reduce) attributes.Add(new AtenText("reduce", "mean"));
            if (add)
            {
                tensors.Add(F([3, 2], 2, 4, 6, 8, 10, 12));
                attributes.Add(new AtenNumber("alpha", 2));
                attributes.Add(new AtenNumber("beta", .5));
                expected = F([3, 2], 31, 38, 3, 4, -19, -26);
            }
        }

        var steps = new List<FxStep>();
        if (schema.WritesState)
        {
            int seed = add ? arity + 1 : arity - 1;
            steps.Add(new(FxOp.Aten, seed, Call: new("new_zeros", "", [seed],
                new(new AtenIntegers("size", [.. expected.Shape.Select(n => (long)n)]), new AtenType("dtype", ScalarType.Float32)))));
        }
        int matrix = tensors.Count + steps.Count;
        steps.Add(new(FxOp.Aten, 0, Call: new(constructor.Name, constructor.Overload,
            [.. Enumerable.Range(0, arity)], new([.. options]))));
        int[] operands = add ? [arity + 1, matrix, arity] : product ? [matrix, arity] :
            matrixSecond ? [arity, matrix] : sampled ? [matrix, arity, arity + 1] : [matrix];
        if (schema.WritesState) operands = [.. operands, tensors.Count];
        steps.Add(new(FxOp.Aten, operands[0], Call: new(projection.Name, projection.Overload, operands, new([.. attributes]))));
        if (schema.WritesState)
            steps.Add(new(FxOp.Aten, matrix + 1, Call: new("clone", "", [matrix + 1], new())));
        if (AtenOperations.IsSparseTransform(schema))
            steps.Add(new(FxOp.Aten, matrix + 1, Call: new("to_dense", "", [matrix + 1], new())));
        return new([.. tensors], new(0, tensors.Count, steps, [tensors.Count + steps.Count - 1]), expected);
    }

    private static Example ComponentExample(LibrarySchema schema)
    {
        static FxTensor I(int[] shape, params long[] values) =>
            new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static FxTensor F(params float[] values) =>
            new(FxElementType.Float32, [values.Length], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

        string field = schema.Name.EndsWith("_copy", StringComparison.Ordinal) ? schema.Name[..^5] : schema.Name;
        bool csr = field is "crow_indices" or "col_indices";
        bool csc = field is "ccol_indices" or "row_indices";
        bool sorted = !field.StartsWith('_');
        FxTensor[] tensors = csr ? [I([4], 0, 2, 2, 3), I([3], 0, 3, 1), F(1, 2, -4)] :
            csc ? [I([5], 0, 1, 2, 2, 3), I([3], 0, 2, 0), F(1, -4, 2)] :
            sorted ? [I([2, 3], 0, 0, 2, 0, 3, 1), F(1, 2, -4)] :
            [I([2, 4], 0, 2, 0, 0, 3, 1, 0, 3), F(1.5f, -4, 1, .5f)];
        var expected = tensors[field is "col_indices" or "row_indices" or "_values" or "values" ? 1 : 0];
        var steps = new List<FxStep>();
        if (schema.WritesState)
        {
            int seed = tensors.Length - 1;
            steps.Add(new(FxOp.Aten, seed, Call: new("new_zeros", "", [seed],
                new(new AtenIntegers("size", [.. expected.Shape.Select(n => (long)n)]),
                    new AtenType("dtype", expected.Type == FxElementType.Float32 ? ScalarType.Float32 : ScalarType.Int64)))));
        }
        var shape = new AtenIntegers("size", [3, 4]);
        int matrix = tensors.Length + steps.Count;
        steps.Add(new(FxOp.Aten, 0, Call: csr ? new("sparse_csr_tensor", "crow_col_value_size", [0, 1, 2], new(shape)) :
            csc ? new("sparse_csc_tensor", "ccol_row_value_size", [0, 1, 2], new(shape)) :
            new("sparse_coo_tensor", "indices_size", [0, 1], new(shape, new AtenFlag("is_coalesced", sorted)))));
        steps.Add(new(FxOp.Aten, matrix, Call: new(schema.Name, schema.Overload,
            schema.WritesState ? [matrix, tensors.Length] : [matrix], new())));
        if (schema.WritesState || AtenOperations.IsComponentView(schema))
            steps.Add(new(FxOp.Aten, matrix + 1, Call: new("clone", "", [matrix + 1], new())));
        return new(tensors, new(0, tensors.Length, steps, [tensors.Length + steps.Count - 1]), expected);
    }

    private static Example AllocateCoo(LibrarySchema schema)
    {
        bool indexed = schema.Name == "_sparse_coo_tensor_with_dims_and_tensors";
        FxTensor[] input = indexed ?
        [
            new(FxElementType.Int64, [2, 2], MemoryMarshal.AsBytes(new long[] { 0, 1, 1, 0 }.AsSpan()).ToArray()),
            new(FxElementType.Float32, [2], MemoryMarshal.AsBytes(new float[] { 3, 5 }.AsSpan()).ToArray())
        ] : [];
        float[] dense = indexed ? [0, 3, 0, 5, 0, 0] : new float[6];
        var axes = new AtenIntegers("size", [2, 3]);
        var options = new List<AtenArgument> { axes };
        if (schema.Name != "sparse_coo_tensor")
        {
            options.Add(new AtenInteger("sparse_dim", 2));
            options.Add(new AtenInteger("dense_dim", 0));
        }
        var steps = new List<FxStep>();
        if (schema.WritesState)
            steps.Add(new(FxOp.Aten, -1, Call: new("sparse_coo_tensor", "size", [], new(axes))));
        else options.Add(new AtenText("layout", "sparse_coo"));
        int value = input.Length + steps.Count;
        steps.Add(new(FxOp.Aten, value == 0 ? -1 : 0, Call: new(schema.Name, schema.Overload,
            [.. Enumerable.Range(0, value)], new([.. options]))));
        steps.Add(new(FxOp.Aten, value, Call: new("to_dense", "", [value], new())));
        return new(input, new(0, input.Length, steps, [value + 1]),
            new(FxElementType.Float32, [2, 3], MemoryMarshal.AsBytes(dense.AsSpan()).ToArray()));
    }

    private static Example LocalSparseWrite(LibrarySchema schema)
    {
        static FxTensor F(int[] dimensions, params float[] values) =>
            new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var source = F([2, 3], 1, 0, 3, 0, 4, 0);
        var larger = F([3, 4], 1, 0, 3, 0, 0, 4, 0, 0, 0, 0, 0, 0);
        var other = F([2, 3], 0, 7, 0, 9, 0, 2);
        var options = new AtenArguments(new AtenIntegers("size", [3, 4]),
            new AtenInteger("sparse_dim", 2), new AtenInteger("dense_dim", 0));
        var inputs = new List<FxTensor> { source };
        FxTensor expected;
        switch (schema.Name)
        {
            case "_coalesced_":
                options = new(new AtenFlag("coalesced", false));
                expected = source;
                break;
            case "sparse_resize_": expected = larger; break;
            case "sparse_resize_and_clear_": expected = F([3, 4], new float[12]); break;
            case "copy_sparse_to_sparse_":
                inputs.Add(other);
                options = new();
                expected = other;
                break;
            case "resize_as_sparse_":
                inputs.Add(F([3, 4], 3, 0, 0, 4, 5, 0, 8, 0, 2, 0, 0, 0));
                options = new();
                expected = larger;
                break;
            default: throw new InvalidDataException();
        }
        var steps = new List<FxStep>();
        for (int i = 0; i < inputs.Count; ++i)
            steps.Add(new(FxOp.Aten, i, Call: new("_to_sparse", "", [i], new())));
        steps.Add(new(FxOp.Aten, inputs.Count, Call: new(schema.Name, "",
            [.. Enumerable.Range(inputs.Count, inputs.Count)], options)));
        int value = 2 * inputs.Count;
        steps.Add(new(FxOp.Aten, value, Call: new("to_dense", "", [value], new())));
        return new([.. inputs], new(0, inputs.Count, steps, [value + 1]), expected);
    }

    private static Example WithSparseDestination(LibrarySchema schema)
    {
        var pure = AtenOperations.FunctionalEquivalent(schema) ?? throw new InvalidDataException();
        var sample = Create(pure);
        var steps = sample.Program.Steps.SkipLast(1).ToList();
        var allocation = steps[^1].Call ?? throw new InvalidDataException();
        int target = sample.Inputs.Length + steps.Count - 1;
        var output = allocation with { Overload = schema.Overload, Slots = [.. allocation.Slots, target] };
        steps.Add(new(FxOp.Aten, output.Slots[0], Call: output));
        var terminal = sample.Program.Steps[^1].Call ?? throw new InvalidDataException();
        steps.Add(new(FxOp.Aten, target + 1, Call: terminal with { Slots = [target + 1] }));
        return sample with { Program = new(0, sample.Inputs.Length, steps, [target + 2]) };
    }
}
