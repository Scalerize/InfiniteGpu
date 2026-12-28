using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsTensorMap(LibrarySchema schema) =>
        schema.Inputs is [{ Type: "Dict[Tensor, t]" or "List[Tuple[Tensor, tVal]]" }, ..] &&
        Collections.ContainsKey((schema.Name, schema.Overload));

    private static CollectionCall BindTensorMap(LibrarySchema schema, CollectionFunction function,
        ReadOnlySpan<CollectionValue> args)
    {
        if (args.Length != schema.Inputs.Length + schema.Attributes.Length) throw InvalidCollection();
        var type = ScalarType.Unknown;
        foreach (var port in schema.Inputs)
        {
            var value = args[port.Position];
            if (port.Type == "Tensor")
            {
                if (value.Kind != CollectionKind.Scalar || !value.Element.TensorOrdinal.HasValue)
                    throw InvalidCollection();
                continue;
            }
            var expected = port.Type switch
            {
                "List[Tuple[Tensor, tVal]]" => CollectionKind.Entries,
                "Dict[Tensor, t]" => CollectionKind.Map,
                _ => throw InvalidCollection()
            };
            if (value.Kind != expected) throw InvalidCollection();
            if (!value.Entries.IsEmpty)
            {
                // CollectionValue guarantees homogeneous keys and homogeneous values.
                var entry = value.Entries[0];
                if (!entry.Key.TensorOrdinal.HasValue) throw InvalidCollection();
                Accept(entry.Value);
            }
        }
        foreach (var attr in schema.Attributes)
        {
            if (attr is not { Position: int position, Type: "t" } || args[position].Kind != CollectionKind.Scalar)
                throw InvalidCollection();
            Accept(args[position].Element);
        }
        return new(function, type);

        void Accept(ModelElement element)
        {
            if (element.TensorOrdinal.HasValue || type != ScalarType.Unknown && type != element.Type)
                throw InvalidCollection();
            type = element.Type;
        }
    }
}
