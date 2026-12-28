using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static IEnumerable<(string Name, string Overload)> DiagnosticSignatures =>
        [("_print", ""), ("warn", "")];

    public static string? DiagnosticKind(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Overload: "", Inputs.Length: 0,
            Outputs.Length: 0, WritesState: false, Since: null, Deprecated: false } ||
            !ReferenceEquals(schema, Resolve(schema.Name, ""))) return null;
        return schema.Name switch
        {
            "_print" when schema.Attributes is [{ Name: "s", Type: "str" }] => "Print",
            "warn" when schema.Attributes is [{ Name: "message", Type: "str" },
                { Name: "stacklevel", Type: "int" }] => "Warn",
            _ => null
        };
    }
}
