using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    // Only closed, bounded containers lower to a dense program. A sequence never crosses a worker boundary.
    internal static bool IsStructural(LibrarySchema schema)
    {
        if (schema is not { Domain: "", Since: int version, Deprecated: false, WritesState: false } ||
            !ReferenceEquals(schema, LibrarySchemas.Standard.Onnx(new("", schema.Name, version)))) return false;
        return (schema.Name, version) switch
        {
            ("Optional", 15) or ("OptionalGetElement" or "OptionalHasElement", 15 or 18) => true,
            ("SequenceConstruct" or "SequenceEmpty" or "SequenceInsert" or "SequenceErase" or
                "SequenceAt" or "SequenceLength" or "ConcatFromSequence", 11) => true,
            ("SequenceMap", 17) or ("SplitToSequence", 11 or 24) => true,
            _ => false
        };
    }
}
