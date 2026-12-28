using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsHistogramGrid(LibrarySchema schema) =>
        schema.Name is "histogramdd" or "_histogramdd_bin_edges";

    private static LibrarySchema? GridFunction(LibrarySchema schema)
    {
        if (schema.Name == "histogramdd")
            return schema is { Mutable: false, Outputs: [{ Type: "Tensor" }, { Type: "List[Tensor]" }] } ? schema : null;
        var pure = Resolve("_histogramdd_bin_edges", "");
        if (pure is not { Mutable: false, Outputs: [{ Type: "List[Tensor]", Alias: null }] }) return null;
        if (ReferenceEquals(schema, pure)) return pure;
        return schema is { Mutable: true, Overload: "out", Outputs.Length: 0, Inputs:
                [_, _, { Name: "out", Type: "List[Tensor]", List: true, Out: true, Alias.Write: true }] } &&
            schema.Attributes.SequenceEqual(pure.Attributes) &&
            schema.Inputs.AsSpan()[..^1].SequenceEqual(pure.Inputs.AsSpan()) ? pure : null;
    }

    private static AtenBinding Distribute(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        if (args.Get("range") is not (null or AtenNone)) throw Unsupported();
        bool multidimensional = schema.Name == "histogramdd" || schema.Name.StartsWith("_histogramdd_", StringComparison.Ordinal);
        int axes = multidimensional && inputs[0].Dimensions is [.., var last] ? checked((int)last) : 1;
        if (axes is < 1 or > 8) throw Unsupported();
        bool explicitBins = schema.Name == "_histogramdd_from_bin_tensors" || schema.Overload is "bins_tensor" or "TensorList_bins";
        int mainInputs = explicitBins ? axes + 1 : 1;
        if (inputs.Count != mainInputs && inputs.Count != mainInputs + 1) throw Invalid();
        bool weighted = inputs.Count != mainInputs;
        // A variable-length list and a following optional tensor share a flat slot array.
        // Keep this overload unweighted until the transport carries both list boundaries.
        if (multidimensional && explicitBins && weighted) throw Unsupported();
        bool density = args.Flag("density");
        long[] bins;
        if (explicitBins)
        {
            bins = new long[axes];
            for (int i = 0; i < axes; ++i)
            {
                if (inputs[i + 1].Dimensions is not [var edges]) throw Invalid();
                bins[i] = edges - 1;
            }
        }
        else if (schema is { Name: "histogramdd", Overload: "int_bins" })
            bins = Enumerable.Repeat(args.Integer("bins"), axes).ToArray();
        else if (multidimensional)
        {
            bins = args.Axes("bins");
            if (bins.Length != axes) throw Invalid();
        }
        else bins = [args.Integer("bins", 100)];
        int edge = schema.Name == "_histogramdd_bin_edges" ? output : output - 1;
        var operation = schema.Name switch
        {
            "histc" => new Histogram(HistogramMethod.Legacy, bins, minimum: (float)args.Number("min", 0),
                maximum: (float)args.Number("max", 0)),
            "bincount" => new Histogram(HistogramMethod.Counts, [args.Integer("minlength")], weighted: weighted),
            "histogram" or "histogramdd" or "_histogramdd_bin_edges" or
                "_histogramdd_from_bin_cts" or "_histogramdd_from_bin_tensors" =>
                new Histogram(explicitBins ? HistogramMethod.Explicit : HistogramMethod.Uniform,
                    bins, multidimensional, weighted, density, edge),
            _ => throw Unsupported()
        };
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));
    }
}
