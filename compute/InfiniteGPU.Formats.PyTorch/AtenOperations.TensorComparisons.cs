using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Tensor dictionary keys use identity. Tensor lists compare their single-element values.
    public static bool IsTensorComparison(LibrarySchema schema) =>
        schema.Inputs is [{ Type: "List[Tensor]" }, ..] && Collections.ContainsKey((schema.Name, schema.Overload));

    private static CollectionCall BindTensorComparison(LibrarySchema schema, CollectionFunction function,
        ReadOnlySpan<CollectionValue> args)
    {
        if (args.Length != schema.Inputs.Length + schema.Attributes.Length) throw InvalidCollection();
        var type = ScalarType.Unknown;
        foreach (var input in schema.Inputs)
        {
            var value = args[input.Position];
            if (input.Type == "List[Tensor]" && value.Kind == CollectionKind.List)
            {
                if (!value.Items.IsEmpty) Check(value.Items[0]);
            }
            else if (input.Type == "Tensor" && value.Kind == CollectionKind.Scalar) Check(value.Element);
            else throw InvalidCollection();
        }
        if (schema.Attributes.Length != 0 && args[^1] is not
            { Kind: CollectionKind.Scalar, Element: { Type: ScalarType.Bool, TensorOrdinal: null } })
            throw InvalidCollection();
        return new(function, type, CompareValues: true);

        void Check(ModelElement item)
        {
            if (!item.TensorOrdinal.HasValue || item.Type is not (ScalarType.Int64 or ScalarType.Bool or ScalarType.Float64) ||
                type != ScalarType.Unknown && item.Type != type) throw InvalidCollection();
            type = item.Type;
        }
    }
}
