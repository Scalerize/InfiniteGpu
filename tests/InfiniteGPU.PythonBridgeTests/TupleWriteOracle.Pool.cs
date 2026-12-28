using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    private static IEnumerable<Sample> Samples(LibrarySchema schema)
    {
        yield return Example(schema);
        if (AtenOperations.Kind(schema) == OperationKind.EmbeddingBag)
        {
            yield return BagExample(schema, true);
            yield break;
        }
        if (!schema.WritesState && AtenOperations.Kind(schema) == OperationKind.OrderStatistics)
        {
            yield return OrderExample(schema, true);
            yield return OrderExample(schema, false) with { NamedTuple = true };
            yield break;
        }
        if (!schema.WritesState && AtenOperations.Kind(schema) == OperationKind.CumulativeExtrema)
        {
            yield return ScanExample(schema, true);
            yield return ScanExample(schema, false) with { NamedTuple = true };
            yield break;
        }
        if (!schema.WritesState && AtenOperations.Kind(schema) == OperationKind.IndexedMaxPool)
        {
            yield return PoolExample(schema, true);
            yield return PoolExample(schema, false) with { Functional = true };
            if (schema.Name.StartsWith("adaptive_", StringComparison.Ordinal))
            {
                var input = PoolExample(schema, false);
                yield return input with { Functional = true, Expected = [input.Expected[0]] };
                int rank = schema.Name[^2] - '0';
                int[] shape = [1, 2, .. Enumerable.Repeat(1, rank)];
                yield return new(input.Inputs, new(new AtenInteger("output_size", 1)),
                    [F(shape, float.NaN, 7)]) { Functional = true, ScalarSize = true };
            }
        }
    }

    private static Sample BagExample(LibrarySchema schema, bool includeLast)
    {
        var counts = I([5], 2, 0, 2, 1, 0);
        var args = new List<AtenArgument> { new AtenInteger("mode", 1), new AtenFlag("include_last_offset", includeLast) };
        if (schema.Overload == "padding_idx")
            args.AddRange([new AtenFlag("sparse", false), new AtenFlag("scale_grad_by_freq", false),
                new AtenNone("padding_idx")]);
        return new([F([3, 2], 4, 8, 1, 3, 7, 5), I([5], 0, 1, 1, 2, 2),
                includeLast ? I([6], 0, 2, 2, 4, 5, 5) : I([5], 0, 2, 2, 4, 5)],
            new([.. args]),
            [F([5, 2], 2.5f, 5.5f, 0, 0, 4, 4, 7, 5, 0, 0), I([5], 0, 0, 2, 2, 3), counts, counts]);
    }

    private static Sample OrderExample(LibrarySchema schema, bool rows)
    {
        bool kth = schema.Name == "kthvalue", ignore = schema.Name == "nanmedian";
        var nan = float.NaN;
        List<AtenArgument> args = [new AtenInteger("dim", rows ? 0 : -1), new AtenFlag("keepdim", rows)];
        if (kth) args.Add(new AtenInteger("k", rows ? 3 : 2));
        var arguments = new AtenArguments([.. args]);
        if (rows)
            return kth ? new([F([3, 2], 2, 6, 1, 4, 0, 5)], arguments,
                [F([1, 2], 2, 6), I([1, 2], 0, 0)]) :
                new([F([3, 2], 2, nan, 1, nan, 0, nan)], arguments,
                    [F([1, 2], 1, nan), I([1, 2], 1, 0)]);
        return kth ? new([F([2, 4], 3, 0, 2, 5, 1, -1, 0, -2)], arguments,
            [F([2], 2, -1), I([2], 2, 1)]) :
            new([F([2, 4], 3, 0, 3, 5, 1, nan, 0, nan)], arguments,
                [F([2], 3, ignore ? 0 : nan), I([2], 0, ignore ? 2 : 1)]);
    }

    private static Sample ScanExample(LibrarySchema schema, bool rows)
    {
        float s = schema.Name is "cummin" or "_cummin_helper" ? -1 : 1;
        var nan = float.NaN;
        var sample = F([2, 5], s, s, 2 * s, 0, 3 * s, s, nan, 2 * s, nan, -s);
        if (rows)
            return new([sample], new(new AtenInteger("dim", 0)),
                [F([2, 5], s, s, 2 * s, 0, 3 * s, s, nan, 2 * s, nan, 3 * s),
                 I([2, 5], 0, 0, 0, 0, 0, 1, 1, 1, 1, 0)]);
        return new([sample], new(new AtenInteger("dim", AtenOperations.IsScanHelper(schema) ? 1 : -1)),
            [F([2, 5], s, s, 2 * s, 2 * s, 3 * s, s, nan, nan, nan, nan),
             I([2, 5], 0, 1, 2, 2, 4, 0, 1, 1, 3, 3)]);
    }

    private static Sample PoolExample(LibrarySchema schema, bool unbatched)
    {
        bool adaptive = schema.Name.StartsWith("adaptive_", StringComparison.Ordinal);
        int rank = schema.Name[^(2 + (adaptive ? 0 : "_with_indices".Length))] - '0';
        if (rank is < 1 or > 3) throw new InvalidDataException("Unknown pooling rank.");
        int output = adaptive && unbatched ? 3 : 2;
        int[] source = Shape(5), result = Shape(output);
        AtenArguments args = adaptive
            ? new(Spatial("output_size", 1, output))
            : new(Spatial("kernel_size", 1, 3), Spatial("stride", 1, 2),
                Spatial("padding", 0, unbatched ? 1 : 0), Spatial("dilation", 1, unbatched ? 2 : 1));

        if (!unbatched)
        {
            // Equal finite maxima choose the first coordinate, multiple NaNs choose the last one.
            return new([F(source, 1, float.NaN, float.NaN, 4, 0, 4, 4, 1, -1, 7)], args,
                [F(result, float.NaN, float.NaN, 4, 7), I(result, 2, 2, 0, 4)]);
        }

        const float low = float.NegativeInfinity;
        var input = F(source, 3, 0, 9, 0, 8, low, low, low, low, low);
        return adaptive
            ? new([input], args, [F(result, 3, 9, 8, low, low, low), I(result, 0, 2, 4, 0, 1, 3)])
            : new([input], args, [F(result, 0, 0, low, low), I(result, 1, 1, 1, 1)]);

        int[] Shape(int last) => [.. unbatched ? new[] { 2 } : new[] { 1, 2 }, .. Enumerable.Repeat(1, rank - 1), last];
        AtenIntegers Spatial(string name, long first, long last) => new(name, [.. Enumerable.Repeat(first, rank - 1), last]);
    }
}
