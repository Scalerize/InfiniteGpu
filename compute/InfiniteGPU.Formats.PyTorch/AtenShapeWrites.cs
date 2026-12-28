using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Metadata changes are only valid on the isolated clone proven by FxPrivateWrites.
    // The operation after the change must read the new layout and own its storage.
    public static bool IsStorageReset(LibrarySchema schema) => (schema.Name, schema.Overload) is
        ("set", "" or "out") or ("set_", "");

    // The Storage argument is not an object on the wire. Slot 1 is the local
    // dense clone that owns all its bytes. FxPrivateWrites proves that lifetime.
    public static bool IsPrivateStorage(LibrarySchema schema) => (schema.Name, schema.Overload) is
        ("set_data", "") or ("set" or "set_", "source_Storage" or "source_Storage_storage_offset") or
        ("set", "source_Storage_out" or "source_Storage_storage_offset_out");

    public static bool IsShapeWrite(LibrarySchema schema) => schema switch
    {
        { Name: "squeeze_", Overload: "" or "dim" or "dims" } => true,
        { Name: "fill_diagonal_", Overload: "" } => true,
        { Name: "copy_", Overload: "int" or "float" or "Tensor" } => true,
        { Name: "set_", Overload: "source_Tensor" or "source_Tensor_storage_offset" } => true,
        { Name: "detach_" or "t_" or "transpose_" or "swapaxes_" or "swapdims_" or "unsqueeze_" or
            "as_strided_" or "resize_" or "resize_as_" or "_resize_output_", Overload: "" } => true,
        _ => false
    };

    private static LibrarySchema? ShapeWriteEquivalent(LibrarySchema source)
    {
        if (source is not { Mutable: true, Deprecated: false, Inputs:
                [{ Name: "self", Type: "Tensor", Position: 0, Out: false, Nullable: false,
                    Alias: { Write: true, Before: ["a"], After: ["a"] } }, ..],
                Outputs: [{ Type: "Tensor", Out: false, Nullable: false,
                    Alias: { Write: true, Before: ["a"], After: ["a"] } }] } ||
            !ReferenceEquals(source, Resolve(source.Name, source.Overload))) return null;

        if (source.Name == "fill_diagonal_")
            return source.Inputs.Length == 1 && source.Attributes is
                [{ Name: "fill_value", Type: "number", Position: 1 }, { Name: "wrap", Type: "bool", Position: 2 }]
                ? Resolve("diagonal_scatter", "") : null;
        var target = source.Name switch
        {
            "t_" => Resolve("t_copy", ""),
            "detach_" => Resolve("detach_copy", ""),
            "copy_" when source.Overload == "Tensor" => Resolve("copy", ""),
            "copy_" => Resolve("fill", "Scalar"),
            "set_" => Resolve("set", "source_Tensor"),
            "transpose_" => Resolve("transpose_copy", "int"),
            "swapaxes_" => Resolve("swapaxes", ""),
            "swapdims_" => Resolve("swapdims", ""),
            "squeeze_" => Resolve("squeeze_copy", source.Overload),
            "unsqueeze_" => Resolve("unsqueeze_copy", ""),
            "as_strided_" => Resolve("as_strided_copy", ""),
            "resize_" or "_resize_output_" => Resolve("view_copy", ""),
            "resize_as_" => Resolve("reshape_as", ""),
            _ => null
        };
        if (target is not { WritesState: false, Outputs: [{ Type: "Tensor", Out: false }] } ||
            !Operations.TryGetValue((source.Name, source.Overload), out var kind) || Kind(target) != kind ||
            source.Inputs.Length != target.Inputs.Length) return null;
        if (source.Name == "resize_as_" && source.Inputs is not
            [_, { Name: "the_template", Type: "Tensor", Position: 1, Out: false, Alias: null }]) return null;

        var attributes = source.Attributes.AsSpan();
        if (source is { Name: "set_", Overload: "source_Tensor_storage_offset" })
            return attributes is [{ Name: "storage_offset", Type: "int", Position: 2 },
                { Name: "size", Type: "List[int]", Position: 3 },
                { Name: "stride", Type: "List[int]", Position: 4, Default: "[]" }] &&
                source.Inputs[1] == target.Inputs[1] ? target : null;
        if (source.Name == "copy_")
        {
            if (source.Overload == "Tensor")
                return source.Inputs is [_, { Name: "other", Type: "Tensor", Position: 1, Alias: null }] &&
                    attributes.IsEmpty && target.Attributes is [{ Name: "non_blocking", Default: "false" }] ? target : null;
            return attributes is [{ Name: "other", Type: var name, Required: true, Position: 1 }] &&
                source.Overload == name && target.Attributes is [{ Name: "value", Type: "number" }] ? target : null;
        }
        if (source.Name == "_resize_output_")
        {
            if (attributes is not [_, { Name: "device", Type: "Device", Position: 2 }]) return null;
            attributes = attributes[..^1];
        }
        if (source.Name is "resize_" or "resize_as_")
        {
            if (attributes is not [.., { Name: "memory_format", Type: "Optional[MemoryFormat]",
                    Required: false, Nullable: true, Default: "null" }]) return null;
            attributes = attributes[..^1];
        }
        return attributes.SequenceEqual(target.Attributes) ? target : null;
    }

    public static DenseFill DiagonalValues(AtenArguments options, ReadOnlySpan<long> shape)
    {
        if (shape.Length != 2 || options.Flag("wrap") && shape[0] > shape[1] + 1) throw Unsupported();
        return new DenseFill([Math.Min(shape[0], shape[1])], FloatLiteral(options.Get("fill_value")));
    }

    public static AtenArguments ShapeWriteArguments(LibrarySchema source, AtenArguments arguments)
    {
        if (!IsShapeWrite(source) || ShapeWriteEquivalent(source) is not { } target) throw Unsupported();
        arguments.Validate(source);
        if (source is { Name: "set_", Overload: "source_Tensor_storage_offset" })
        {
            // The input is itself a new dense clone, never a view onto caller storage.
            // Binding also requires these axes to match the checked source exactly.
            var size = arguments.Axes("size");
            var stride = arguments.Axes("stride");
            if (arguments.Integer("storage_offset") != 0 || size.Length is 0 or > 8 ||
                stride.Length != 0 && stride.Length != size.Length) throw Unsupported();
            long contiguous = 1;
            for (int i = size.Length - 1; i >= 0; --i)
            {
                if (size[i] < 1 || size[i] > int.MaxValue / contiguous ||
                    stride.Length != 0 && stride[i] != contiguous) throw Unsupported();
                contiguous *= size[i];
            }
            arguments = new();
        }
        if (source.Name == "copy_" && source.Overload != "Tensor")
            arguments = new(arguments.Values[0] with { Name = "value" });
        if (source.Name == "_resize_output_")
        {
            if (arguments.Get("device") is not AtenText { Value: "cpu" } ||
                arguments.Axes("size").Any(n => n < 1)) throw Unsupported();
            arguments = new([.. arguments.Values.Where(a => a.Name != "device")]);
        }
        if (source.Name is "resize_" or "resize_as_")
        {
            // Resizing is equivalent to a reshape only without an allocation,
            // truncation, inferred sizes or a change of memory format.
            if (arguments.Get("memory_format") is not (null or AtenNone) ||
                arguments.Axes("size").Any(n => n < 1)) throw Unsupported();
            arguments = new([.. arguments.Values.Where(a => a.Name != "memory_format")]);
        }
        arguments.Validate(target);
        return arguments;
    }
}
