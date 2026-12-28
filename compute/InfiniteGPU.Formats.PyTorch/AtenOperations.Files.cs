using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public enum TensorFileCommand { ReadTensor, ReadIntoTensor, SaveTensor }

public static partial class AtenOperations
{
    public static IEnumerable<(string Name, string Overload)> FileSignatures =>
        [("from_file", ""), ("from_file", "out"), ("save", "")];

    public static TensorFileCommand? FileCommand(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false } ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        return schema switch
        {
            { Name: "from_file", Overload: "", Inputs.Length: 0, WritesState: false,
                Outputs: [{ Type: "Tensor" }] } => TensorFileCommand.ReadTensor,
            { Name: "from_file", Overload: "out", Inputs: [{ Out: true }], WritesState: true,
                Outputs: [{ Type: "Tensor" }] } => TensorFileCommand.ReadIntoTensor,
            { Name: "save", Overload: "", Inputs.Length: 0, Outputs.Length: 0,
                Attributes: [{ Name: "item" }, { Name: "filename", Type: "str" }] } => TensorFileCommand.SaveTensor,
            _ => null
        };
    }
}
