using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding BindSampledAxis(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args)
    {
        if (args.Flag("pin_memory") || args.Get("layout") is not (null or AtenNone) ||
            args.Get("device") is not (null or AtenNone) ||
            args.Get("dtype") is not (null or AtenNone or AtenType { Value: ScalarType.Float32 }))
            throw Unsupported();

        var literals = new List<AtenLiteral>();
        int port = 0;
        int Index(string key)
        {
            if (args.Get(key) is not { } value) return port++;
            float endpoint = FloatLiteral(value);
            literals.Add(new(ScalarType.Float32, BitConverter.GetBytes(endpoint)));
            return inputs.Count + literals.Count - 1;
        }

        int start = Index("start");
        int end = Index("end");
        if (port != inputs.Count || inputs.Any(t => t.Type != ScalarType.Float32 || t.Dimensions.Length != 0))
            throw Invalid();
        bool log = schema.Name == "logspace";
        var operation = new SampledAxis(log ? OperationKind.LogSpace : OperationKind.LinearSpace,
            args.Integer("steps"), log ? (float)args.Number("base", 10) : 1);
        return new(operation, [start, end], [.. literals],
            RegionShapes.Infer(operation, [new(ScalarType.Float32, []), new(ScalarType.Float32, [])]));
    }

    // Static coordinates use an ordinary, bounded signed constant. The number of
    // iterations is bounded by the payload, even when the source dimensions are large.
    private static TensorLiteral TriangularCoordinates(bool upper, AtenArguments args, ScalarType? type)
    {
        if (type is not (null or ScalarType.Int64)) throw Unsupported();
        long rows = args.Integer("row"), columns = args.Integer("col"), offset = args.Integer("offset");
        if (rows is < 1 or > int.MaxValue || columns is < 1 or > int.MaxValue) throw Invalid();
        if (upper && offset >= columns || !upper && offset <= -rows) throw Unsupported();
        offset = Math.Clamp(offset, -rows, columns);
        long first = upper ? 0 : Math.Max(0, -offset);
        long end = upper ? Math.Min(rows, columns - offset) : rows;
        if (end - first > TensorLiteral.MaximumElements / 2) throw Unsupported();
        long count = 0;
        for (long i = first; i < end; i++)
        {
            count += upper ? columns - Math.Max(0, i + offset) : Math.Min(columns, i + offset + 1);
            if (count > TensorLiteral.MaximumElements / 2) throw Unsupported();
        }
        long[] indices = new long[count * 2];
        int n = 0;
        for (long i = first; i < end; i++)
        {
            long left = upper ? Math.Max(0, i + offset) : 0;
            long right = upper ? columns : Math.Min(columns, i + offset + 1);
            for (long j = left; j < right; j++)
            {
                indices[n] = i;
                indices[count + n++] = j;
            }
        }
        return TensorLiteral.Integers([2, count], indices);
    }

    public static bool IsPrivateFactory(LibrarySchema schema) => schema.Name is
        "linspace" or "logspace" or "tril_indices" or "triu_indices" or
        "hann_window" or "hamming_window" or "blackman_window" or "bartlett_window" or "kaiser_window" or
        "arange" or "range" or "eye" or "ones" or "zeros" or "full" or "scalar_tensor" or "_efficientzerotensor";

    private static LibrarySchema? FactoryEquivalent(LibrarySchema mutation)
    {
        if (mutation is not { Mutable: true, Deprecated: false, Inputs: [.., { Name: "out", Out: true,
                Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } }],
                Outputs: [{ Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } }] } ||
            !ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload)) ||
            !Operations.TryGetValue((mutation.Name, mutation.Overload), out var kind)) return null;
        string? overload = (mutation.Name, mutation.Overload) switch
        {
            ("range", "out") => "step",
            ("range", "out_") => "",
            ("arange", "start_out") => "start_step",
            (_, "out") => "",
            (_, var name) when name.EndsWith("_out", StringComparison.Ordinal) => name[..^4],
            _ => null
        };
        if (overload == null || Resolve(mutation.Name, overload) is not { WritesState: false } pure ||
            Kind(pure) != kind || !mutation.Inputs.AsSpan()[..^1].SequenceEqual(pure.Inputs) ||
            mutation.Inputs[^1].Position != mutation.Inputs.Length - 1 + mutation.Attributes.Length ||
            pure.Attributes.Length != mutation.Attributes.Length + 4 ||
            !pure.Attributes.AsSpan()[..^4].SequenceEqual(mutation.Attributes))
            return null;
        ReadOnlySpan<string> options = ["dtype", "layout", "device", "pin_memory"];
        for (int i = 0; i < options.Length; i++)
        {
            var option = pure.Attributes[mutation.Attributes.Length + i];
            if (option.Name != options[i] || option.Required || !option.KeywordOnly ||
                option.Position != mutation.Inputs[^1].Position + i) return null;
        }
        return pure;
    }
}
