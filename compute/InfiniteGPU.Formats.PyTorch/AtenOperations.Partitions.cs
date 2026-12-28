using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    /// <summary>Tensor-list results with independently selectable slices, distinct from elementwise maps.</summary>
    public static bool IsPartition(LibrarySchema schema) => schema.Name is
        "split" or "split_copy" or "split_with_sizes" or "split_with_sizes_copy" or
        "unsafe_split" or "unsafe_split_with_sizes" or "chunk" or "unsafe_chunk" or
        "tensor_split" or "hsplit" or "vsplit" or "dsplit" or "unbind" or "unbind_copy" &&
        schema is { Dialect: "aten", Inputs: [{ Type: "Tensor", List: false }, ..] } &&
        Operations.TryGetValue((schema.Name, schema.Overload), out var kind) && kind == OperationKind.Slice;

    // "unsafe" only changes the PyTorch version counter. Its results still share storage.
    public static bool PartitionCopies(LibrarySchema schema) => schema.Name is
        "split_copy" or "split_with_sizes_copy" or "unbind_copy";

    private static LibrarySchema? PurePartition(LibrarySchema mutation)
    {
        if (mutation is not { Mutable: true, Outputs.Length: 0,
            Inputs: [{ List: false, Out: false }, { List: true, Out: true, Type: "List[Tensor]" }] }) return null;
        var overload = mutation.Overload switch
        {
            "Tensor_out" => "Tensor",
            "int_out" => "int",
            "out" => "",
            _ => null
        };
        if (overload == null || Resolve(mutation.Name, overload) is not { WritesState: false,
            Inputs: [{ List: false }], Outputs: [{ Type: "List[Tensor]", List: true }] } pure ||
            !mutation.Attributes.SequenceEqual(pure.Attributes) || !IsPartition(pure)) return null;
        return pure;
    }

    public static int KnownPartitionCount(LibrarySchema schema, AtenArguments arguments)
    {
        arguments.Validate(schema);
        if (!IsPartition(schema) || schema.WritesState) throw Unsupported();
        if (arguments.Get("split_sizes") is AtenIntegers sizes) return sizes.Values.Length;
        if (arguments.Get("split_size") is AtenIntegers parts) return parts.Values.Length;
        if (arguments.Get("indices") is AtenIntegers cuts) return cuts.Values.Length + 1;
        return arguments.Integer("sections") is > 0 and <= int.MaxValue
            ? (int)arguments.Integer("sections") : throw Unsupported();
    }

    /// <summary>Computes a checked list length from real operand shapes, independently of FX metadata.</summary>
    public static int PartitionCount(LibrarySchema schema, TensorSpec input, AtenArguments arguments,
        ReadOnlySpan<long> positions = default, bool scalar = false)
    {
        arguments.Validate(schema);
        if (!IsPartition(schema) || schema.WritesState) throw Unsupported();
        return Partition(schema, input, arguments, 0, positions, scalar).Section.Count;
    }

    private static AtenBinding PartitionCall(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, int output, int listLength, ReadOnlySpan<long> positions)
    {
        bool byTensor = schema.Overload == "tensor_indices_or_sections";
        if (byTensor && (inputs[1].Type != ScalarType.Int64 || inputs[1].Dimensions.Length > 1 ||
            positions.Length != (inputs[1].Dimensions.IsEmpty ? 1 : inputs[1].Dimensions[0])) ||
            !byTensor && !positions.IsEmpty) throw Invalid();
        var (axis, section) = Partition(schema, inputs[0], arguments, output, positions,
            byTensor && inputs[1].Dimensions.IsEmpty);
        if (listLength != 0 && listLength != section.Count) throw Invalid();
        var slice = section.Select(inputs[0].Dimensions.Length, axis, schema.Name is "unbind" or "unbind_copy");
        return new(slice, [0], [], RegionShapes.Infer(slice, [inputs[0]]));
    }

    private static (int Axis, TensorSection Section) Partition(LibrarySchema schema, TensorSpec source,
        AtenArguments arguments, int output, ReadOnlySpan<long> positions, bool scalar)
    {
        int rank = source.Dimensions.Length;
        long dim = schema.Name switch
        {
            "hsplit" => rank == 1 ? 0 : 1,
            "vsplit" => rank >= 2 ? 0 : throw Invalid(),
            "dsplit" => 2,
            _ => arguments.Integer("dim")
        };
        if (dim < -rank || dim >= rank) throw Invalid();
        int axis = (int)(dim < 0 ? dim + rank : dim);
        long size = source.Dimensions[axis];
        var section = schema.Name switch
        {
            "unbind" or "unbind_copy" => TensorSection.FixedWidth(size, 1, output),
            "chunk" or "unsafe_chunk" => TensorSection.Chunks(size, arguments.Integer("chunks"), output),
            "hsplit" or "vsplit" or "dsplit" when schema.Overload == "int" =>
                TensorSection.Sections(size, arguments.Integer("sections"), output, equal: true),
            "tensor_split" when schema.Overload == "sections" =>
                TensorSection.Sections(size, arguments.Integer("sections"), output, equal: false),
            "tensor_split" when schema.Overload == "tensor_indices_or_sections" =>
                scalar && positions.Length == 1 ? TensorSection.Sections(size, positions[0], output, equal: false) :
                !scalar && !positions.IsEmpty ? TensorSection.Cuts(size, positions, output) : throw Invalid(),
            "hsplit" or "vsplit" or "dsplit" or "tensor_split" =>
                TensorSection.Cuts(size, arguments.Axes("indices"), output),
            "split" or "split_copy" or "unsafe_split" when schema.Overload == "Tensor" =>
                TensorSection.FixedWidth(size, arguments.Integer("split_size"), output),
            "split" when schema.Overload == "sizes" =>
                TensorSection.Sizes(size, arguments.Axes("split_size"), output),
            _ => TensorSection.Sizes(size, arguments.Axes("split_sizes"), output)
        };
        return (axis, section);
    }
}
