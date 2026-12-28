using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int SelectionCalls = 9;
    internal const int RunSelectionCalls = 8;
    internal const int UniqueWrites = 5;

    private static bool IsUniqueWrite(LibrarySchema schema) => schema.WritesState &&
        AtenOperations.Kind(schema) == OperationKind.Unique;

    // Reserve the maximum logical extent, irrespective of how many duplicates the
    // native call finds. Out tensors shrink during the call, never grow.
    private static FxTensor Destination(Sample sample, LibrarySchema schema, int projection)
    {
        var result = sample.Expected[projection];
        if (!IsUniqueWrite(schema)) return result;
        var shape = sample.Inputs[0].Shape;
        int? axis = sample.Arguments.Values.OfType<AtenInteger>().SingleOrDefault(a => a.Name == "dim") is { } dim
            ? checked((int)(dim.Value < 0 ? dim.Value + shape.Length : dim.Value)) : null;
        int extent = axis is int d ? shape[d] : shape.Aggregate(1, (a, b) => checked(a * b));
        return result with { Shape = projection == 0 ? axis.HasValue ? shape : [extent]
            : projection == 1 && !axis.HasValue ? shape : [extent] };
    }

    internal static bool IsRunSelection(LibrarySchema schema) =>
        AtenOperations.IsCoordinateTuple(schema) ||
        schema.Overload.Length == 0 && schema.Name is "unique_consecutive" or "unique_dim_consecutive";

    private static bool IsSelection(LibrarySchema schema) =>
        IsRunSelection(schema) ||
        schema.Overload.Length == 0 &&
        schema.Name is "argwhere" or "nonzero" or "masked_select" or "_unique" or "_unique2" or "unique_dim";

    private static IEnumerable<Sample> SelectionSamples(LibrarySchema schema)
    {
        yield return SelectionCase(schema, false);
        if (schema.Name is "argwhere" or "nonzero" or "masked_select" || IsRunSelection(schema))
            yield return SelectionCase(schema, true);
    }

    private static Sample SelectionCase(LibrarySchema schema, bool empty)
    {
        var inverse = new AtenFlag("return_inverse", true);
        var counts = new AtenFlag("return_counts", true);
        var values = F([2, 3], 0, 3, -2, 0, 0, 1);
        var repeated = F([2, 3], 2, 0, 2, 1, 0, 0);
        var mask = new FxTensor(FxElementType.Bool, [2, 3], empty ? new byte[6] : [0, 1, 1, 0, 0, 1]);
        var index = I([2, 3], 2, 0, 2, 1, 0, 0);
        var unique = F([3], 0, 1, 2);
        return schema.Name switch
        {
            "nonzero_numpy" or "where" => new([schema.Name == "where" ? mask :
                empty ? F([2, 3], new float[6]) : values], new(),
                [empty ? I([0]) : I([3], 0, 0, 1), empty ? I([0]) : I([3], 1, 2, 2)]),
            "unique_consecutive" => empty
                ? new([I([1, 1], 12)], new(inverse, counts), [I([1], 12), I([1, 1], 0), I([1], 1)])
                : new([F([2, 4], 2, 2, 1, 1, 1, 3, 3, 2)], new(inverse, counts),
                    [F([4], 2, 1, 3, 2), I([2, 4], 0, 0, 1, 1, 1, 2, 2, 3), I([4], 2, 3, 2, 1)]),
            "unique_dim_consecutive" => empty
                ? new([F([3, 2], 8, 2, 8, 2, 8, 2)], new(new AtenInteger("dim", 0), inverse, counts),
                    [F([1, 2], 8, 2), I([3], 0, 0, 0), I([1], 3)])
                : new([F([2, 4], 3, 3, 4, 3, 7, 7, 1, 7)], new(new AtenInteger("dim", -1), inverse, counts),
                    [F([2, 3], 3, 4, 3, 7, 1, 7), I([4], 0, 0, 1, 2), I([3], 2, 1, 1)]),
            "nonzero" or "argwhere" => new([empty ? F([2, 3], new float[6]) : values], new(),
                [empty ? I([0, 2]) : I([3, 2], 0, 1, 0, 2, 1, 2)]),
            "masked_select" => new([values, mask], new(), [empty ? F([0]) : F([3], 3, -2, 1)]),
            "_unique" => new([repeated], new(inverse), [unique, index]),
            "_unique2" => new([repeated], new(inverse, counts), [unique, index, I([3], 3, 1, 2)]),
            "unique_dim" => new([F([3, 2], 3, 4, 1, 2, 3, 4)], new(new AtenInteger("dim", 0), inverse, counts),
                [F([2, 2], 1, 2, 3, 4), I([3], 1, 0, 1), I([2], 1, 2)]),
            _ => throw new InvalidDataException("Unknown terminal selection.")
        };
    }

    private static FxTensor CheckSelectionResult(Frame f, nint torch, Tensors tensors, nint native, FxTensor result,
        ref int budget)
    {
        // A terminal result can contain zero elements. The input reader deliberately
        // does not allow such a tensor. Compare metadata before accessing the bytes.
        nint restored = tensors.Write(result);
        var shape = f.Attr(native, "shape");
        if (f.Attr(native, "dtype") != f.Attr(restored, "dtype") ||
            Frame.Count(shape) != result.Shape.Length ||
            result.Shape.Where((size, d) => size != Frame.Int32(f.Item(shape, d))).Any() ||
            Frame.Int32(f.Invoke(torch, "equal", native, restored)) != 1)
            throw new InvalidDataException("An FX selection lost its shape, dtype or values.");
        if (result.CoordinateRows && result.Data.Length != 0)
        {
            var strides = f.Invoke(native, "stride");
            var actual = f.Invoke(restored, "stride");
            for (int d = 0; d < result.Shape.Length; ++d)
                if (Frame.Int64(f.Item(strides, d)) != Frame.Int64(f.Item(actual, d)))
                    throw new InvalidDataException("A coordinate selection changed its PyTorch strides.");
        }
        return result.Data.Length == 0 ? result : tensors.Read(f.Invoke(native, "contiguous"), ref budget);
    }
}
