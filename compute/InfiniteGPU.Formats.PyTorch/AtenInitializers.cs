using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // JIT initialization helpers intentionally suppress gradients. Only map the
    // four pinned mutations with a declared write and a single tensor alias.
    public static bool IsInitializer(LibrarySchema schema) => schema.Overload.Length == 0 &&
        schema.Name is "_no_grad_normal_" or "_no_grad_uniform_" or "_no_grad_zero_" or "_no_grad_fill_";

    private static LibrarySchema? InitializerEquivalent(LibrarySchema mutation)
    {
        if (mutation is not { WritesState: true, Mutable: true, Deprecated: false,
                Inputs: [{ Name: "tensor", Type: "Tensor", Out: false, Alias: { Write: true, Before: ["a"], After: ["a"] } }],
                Outputs: [{ Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } }] } ||
            !ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload))) return null;
        var pure = mutation.Name switch
        {
            "_no_grad_normal_" when Pair("mean", "std") => Resolve("normal_functional", ""),
            "_no_grad_uniform_" when Pair("a", "b") => Resolve("uniform", ""),
            "_no_grad_fill_" when mutation.Attributes is [{ Name: "val", Type: "float", Required: true }] =>
                Resolve("fill", "Scalar"),
            "_no_grad_zero_" when mutation.Attributes.Length == 0 => Resolve("zero", ""),
            _ => null
        };
        return pure is { WritesState: false, Inputs: [{ Type: "Tensor", Alias: null }],
                   Outputs: [{ Type: "Tensor", Alias: null }] } &&
               Operations.TryGetValue((mutation.Name, mutation.Overload), out var kind) && Kind(pure) == kind
            ? pure : null;

        bool Pair(string a, string b) => mutation.Attributes is
            [{ Name: var first, Type: "float", Required: true },
             { Name: var second, Type: "float", Required: true },
             { Name: "generator", Type: "Optional[Generator]", Nullable: true }] && first == a && second == b;
    }

    public static AtenArguments InitializerArguments(LibrarySchema source, AtenArguments arguments)
    {
        if (!IsInitializer(source) || InitializerEquivalent(source) is not { } target) throw Unsupported();
        arguments.Validate(source);
        AtenArguments result = new([.. arguments.Values.Select(a => a.Name switch
        {
            "a" => a with { Name = "from" },
            "b" => a with { Name = "to" },
            "val" => a with { Name = "value" },
            _ => a
        })]);
        result.Validate(target);
        return result;
    }
}
