using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    private sealed record Sample(FxTensor[] Inputs, AtenArguments Arguments, FxTensor[] Expected, int[]? Order = null)
    {
        internal bool Functional { get; init; }
        internal bool ScalarSize { get; init; }
        internal bool NamedTuple { get; init; }
        internal int[] Operands => Order ?? [.. Enumerable.Range(0, Inputs.Length)];
        internal FxRegion Plan(LibrarySchema schema)
        {
            int n = Inputs.Length, count = Expected.Length;
            int[] slots = schema.WritesState ? [.. Operands, .. Enumerable.Range(n, count)] : Operands;
            var call = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, slots, Arguments));
            var steps = schema.WritesState
                ? Enumerable.Range(0, count).Select(i => Allocation(Destination(this, schema, i))).ToList() : [];
            int first = n + steps.Count;
            if (AtenOperations.IsCoordinateTuple(schema)) steps.AddRange(call.PartitionResults(count));
            else if (count == 1) steps.Add(call);
            else steps.AddRange(call.TupleResults() ?? throw new InvalidDataException("A tuple mutation lost a result."));
            if (IsSelection(schema)) return new(0, n, steps, [.. Enumerable.Range(first, count)]);
            for (int i = 0; i < count; ++i)
            {
                int slot = first + i;
                steps.Add(new(FxOp.Aten, slot, Call: new("clone", "", [slot], IsUniqueWrite(schema)
                    ? new(new AtenText("memory_format", "contiguous_format")) : new())));
            }
            return new(0, n, steps, [.. Enumerable.Range(first + count, count)]);
        }

        private static FxStep Allocation(FxTensor item)
        {
            var size = new AtenIntegers("size", Array.ConvertAll(item.Shape, i => (long)i));
            var args = item.Type switch
            {
                FxElementType.Int64 => new AtenArguments(size, new AtenType("dtype", ScalarType.Int64)),
                FxElementType.Int32 => new AtenArguments(size, new AtenType("dtype", ScalarType.Int32)),
                FxElementType.Bool => new AtenArguments(size, new AtenType("dtype", ScalarType.Bool)),
                _ => new AtenArguments(size)
            };
            return new(FxOp.Aten, 0, Call: new("new_zeros", "", [0], args));
        }
    }

    private static Sample Example(LibrarySchema schema)
    {
        if (AtenOperations.IsSpatialKernel(schema)) return SpatialCase(schema);
        if (IncludesObjective(schema)) return ObjectiveSample(schema);
        if (IsHistogram(schema)) return HistogramCase(schema);
        if (IsMargin(schema)) return MarginCase(schema);
        if (IsFraction(schema)) return FractionCase(schema);
        if (AtenOperations.IsPackedSequence(schema)) return PackedCase(schema);
        if (IsSelection(schema) || IsUniqueWrite(schema)) return SelectionCase(schema, false);
        if (IsAdjoint(schema)) return AdjointExample(schema);
        if (IsComponent(schema)) return ComponentCase(schema);
        if (IsBatchStage(schema)) return StageSample(schema);
        if (IsCtc(schema)) return AlignmentSample(schema);
        if (IsCell(schema)) return CellSample(schema);
        if (IsMoment(schema)) return MomentCase(schema);
        if (IsGridAdjoint(schema)) return GridAdjointSamples(schema).First();
        if (AtenOperations.Kind(schema) == OperationKind.EmbeddingBag) return BagExample(schema, false);
        if (AtenOperations.Kind(schema) == OperationKind.OrderStatistics) return OrderExample(schema, false);
        if (AtenOperations.Kind(schema) == OperationKind.CumulativeExtrema) return ScanExample(schema, false);
        if (AtenOperations.Kind(schema) == OperationKind.IndexedMaxPool) return PoolExample(schema, false);
        var matrix = F([2, 3], 0, 3, 2, -1, 5, 4);
        var dim = new AtenInteger("dim", 1);
        var stable = new AtenFlag("stable", true);
        switch (schema.Name)
        {
            case "_aminmax" when schema.Overload == "out":
                return new([matrix], new(), [F([], -1), F([], 5)]);
            case "aminmax" or "_aminmax":
                return new([matrix], new(dim), [F([2], 0, -1), F([2], 3, 5)]);
            case "min":
                return new([matrix], new(dim), [F([2], 0, -1), I([2], 0, 0)]);
            case "max":
                return new([matrix], new(dim), [F([2], 3, 5), I([2], 1, 1)]);
            case "sort":
                return new([matrix], schema.Overload == "values_stable" ? new(dim, stable) : new(dim),
                    [F([2, 3], 0, 2, 3, -1, 4, 5), I([2, 3], 0, 2, 1, 0, 2, 1)]);
            case "topk":
                return new([matrix], new(new AtenInteger("k", 2), dim),
                    [F([2, 2], 3, 2, 5, 4), I([2, 2], 1, 2, 1, 2)]);
            case "std_mean" or "var_mean":
                return new([F([2, 2], 1, 3, 4, 8)], new(new AtenIntegers("dim", [1]), new AtenInteger("correction", 0)),
                    [F([2], 1, schema.Name == "std_mean" ? 2 : 4), F([2], 2, 6)]);
            case "_weight_norm_interface":
                return new([F([2, 2], 0, 2, 4, 0), F([2, 1], 1, -4)], new(),
                    [F([2, 2], 0, 1, -4, 0), F([2, 1], 2, 4)]);
            case "_weight_norm_interface_backward":
                return new([F([2, 2], 1, 2, 3, 4), F([2, 2], 0, 2, 4, 0), F([2, 1], 1, -4), F([2, 1], 2, 4)],
                    new(new AtenInteger("dim", 0)), [F([2, 2], .5f, 0, 0, -4), F([2, 1], 2, 3)]);
            case "native_batch_norm" or "_native_batch_norm_legit" or "native_batch_norm_backward":
            {
                int[] shape = [2, 2, 2];
                var input = F(shape, 0, 2, -4, -2, 0, 2, -4, -2);
                var weight = F([2], 2, 4);
                var mean = F([2], 1, -3);
                var inverse = F([2], .5f, .5f);
                var eps = new AtenNumber("eps", 3);
                if (schema.Name == "native_batch_norm_backward")
                    return new([F(shape, 1, 3, 2, 4, 5, 7, 6, 8), input, weight, mean, inverse],
                        new(new AtenFlag("train", true), eps, new AtenIntegers("output_mask", [1, 1, 1])),
                        [F(shape, -2.75f, -1.25f, -5.5f, -2.5f, 1.25f, 2.75f, 2.5f, 5.5f),
                            F([2], 2, 2), F([2], 16, 20)]);
                return new([input, weight, F([2], 1, -1)],
                    new(new AtenFlag("training", true), new AtenNumber("momentum", .125), eps),
                    [F(shape, 0, 2, -3, 1, 0, 2, -3, 1), mean, inverse]);
            }
            case "native_layer_norm" or "native_group_norm" or "native_layer_norm_backward" or "native_group_norm_backward":
            {
                bool group = schema.Name.StartsWith("native_group", StringComparison.Ordinal);
                bool backward = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
                int[] shape = group ? [2, 2, 1] : [2, 2];
                var input = F(shape, 0, 0, 0, 0);
                var weight = F([2], 1, 2);
                var bias = F([2], .5f, -1);
                var mean = F([2, 1], 0, 0);
                var inverse = F([2, 1], 2, 2);
                var seed = F(shape, 1, 1, 1, 1);
                AtenArgument[] args = group
                    ? [new AtenInteger("N", 2), new AtenInteger("C", 2), new AtenInteger("HxW", 1), new AtenInteger("group", 1)]
                    : [new AtenIntegers("normalized_shape", [2])];
                if (!backward)
                    return new([input, weight, bias], new([.. args, new AtenNumber("eps", .25)]),
                        [F(shape, .5f, -1, .5f, -1), mean, inverse]);
                return new(group ? [seed, input, mean, inverse, weight] : [seed, input, mean, inverse, weight, bias],
                    new([.. args, new AtenIntegers("output_mask", [1, 1, 1])]),
                    [F(shape, -1, 1, -1, 1), F([2], 0, 0), F([2], 2, 2)]);
            }
            case "nll_loss_forward" or "nll_loss2d_forward":
            {
                bool image = schema.Name == "nll_loss2d_forward";
                return new([F(image ? [1, 2, 1, 2] : [2, 2], -1, -2, -3, -4),
                    I(image ? [1, 1, 2] : [2], 0, 1), F([2], 1, 1)],
                    new(new AtenInteger("reduction", 1), new AtenInteger("ignore_index", -100)),
                    [F([], 2.5f), F([], 2)]);
            }
            case "_transform_bias_rescale_qkv":
                return new([F([1, 2, 6], 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12), F([6], new float[6])],
                    new(new AtenInteger("num_heads", 2)),
                    [F([1, 2, 2, 1], 1, 7, 2, 8), F([1, 2, 2, 1], 3, 9, 4, 10), F([1, 2, 2, 1], 5, 11, 6, 12)]);
            case "_native_multi_head_attention":
                return new([F([1, 2, 2], 1, 2, 3, 4), F([6, 2], new float[12]), F([6], new float[6]),
                    F([2, 2], 1, 0, 0, 1), F([2], 2, -1)],
                    new(new AtenInteger("embed_dim", 2), new AtenInteger("num_head", 2)),
                    [F([1, 2, 2], 2, -1, 2, -1), F([1, 2, 2], .5f, .5f, .5f, .5f)], [0, 0, 0, 1, 2, 3, 4]);
            default: throw new InvalidDataException("A destination tuple has no numerical case.");
        }
    }

    private static FxTensor F(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    private static FxTensor I(int[] shape, params long[] values) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
