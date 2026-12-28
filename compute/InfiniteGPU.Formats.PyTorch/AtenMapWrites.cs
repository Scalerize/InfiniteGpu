using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static (string Name, string Overload) WritableSignature((string Name, string Overload) pure, bool output)
    {
        var (name, overload) = pure;
        // ATen has maximum/minimum but their private tensor writes are clamp_min_/clamp_max_.
        // These are also the exact tensor forms used by our Max / Min lowering.
        if (!output && overload == "" && name is "maximum" or "minimum")
            return (name == "maximum" ? "clamp_min_" : "clamp_max_", "Tensor");
        if (!output)
            return (name + "_", name == "pow" && overload.StartsWith("Tensor_", StringComparison.Ordinal)
                ? overload[7..] : overload);
        return (name, overload switch
        {
            "" when name == "max" => "unary_out",
            "" => "out",
            "Tensor" when name is "add" or "mul" or "div" or "sub" => "out",
            _ => overload + "_out"
        });
    }

    // Both the list-level and per-element write must have the exact functional counterpart.
    // A blank result list is intentional. FX can only use the updated temporary through
    // the original tensor references, never through an invented return value.
    private static LibrarySchema? FunctionalMap(LibrarySchema mutation)
    {
        if (mutation.Deprecated || !ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload)) ||
            !Operations.TryGetValue((mutation.Name, mutation.Overload), out var kind)) return null;
        bool output = mutation.Inputs[^1].Out;
        var destination = output ? mutation.Inputs[^1] : mutation.Inputs[0];
        if (destination is not { Alias: { Write: true, Before: [], After: [] }, Nullable: false } ||
            destination.Name != (output ? "out" : "self") ||
            !output && !mutation.Name.EndsWith('_')) return null;
        var pure = Resolve(output ? mutation.Name : mutation.Name[..^1],
            output ? OutputBase(mutation.Name, mutation.Overload) : mutation.Overload);
        if (pure is not { WritesState: false } || !IsMap(pure) || Kind(pure) != kind ||
            !pure.Attributes.SequenceEqual(mutation.Attributes)) return null;
        if (output)
        {
            if (destination.Position != mutation.Inputs.Length + mutation.Attributes.Length - 1 ||
                !pure.Inputs.AsSpan().SequenceEqual(mutation.Inputs.AsSpan()[..^1])) return null;
        }
        else if (pure.Inputs[0] != destination with { Alias = null } ||
                 !pure.Inputs.AsSpan(1).SequenceEqual(mutation.Inputs.AsSpan(1))) return null;
        var element = ElementSignature(pure.Name[MapPrefix.Length..], pure.Overload);
        var write = WritableSignature(element, output);
        var equivalent = (element, output) switch
        {
            (("maximum", ""), false) => ("clamp_min", "Tensor"),
            (("minimum", ""), false) => ("clamp_max", "Tensor"),
            _ => element
        };
        if (Resolve(write.Name, write.Overload) is not { WritesState: true } scalar ||
            FunctionalEquivalent(scalar) is not { } functional ||
            (functional.Name, functional.Overload) != equivalent ||
            Kind(functional) != kind) return null;
        return pure;
    }

    private static LibrarySchema WritableElement(LibrarySchema source)
    {
        var pure = FunctionalMap(source) ?? throw Unsupported();
        var element = ElementSignature(pure.Name[MapPrefix.Length..], pure.Overload);
        var write = WritableSignature(element, source.Inputs[^1].Out);
        return Resolve(write.Name, write.Overload) ?? throw Unsupported();
    }

    private static AtenTensorMap ExpandMapWrite(LibrarySchema source, IReadOnlyList<int[]> operands,
        AtenArguments arguments, IReadOnlyList<AtenArgument>? scalars)
    {
        bool output = source.Inputs[^1].Out;
        int destination = output ? operands.Count - 1 : 0;
        var written = operands[destination].ToHashSet();
        if (written.Count != operands[destination].Length ||
            operands.Where((_, i) => i != destination).Any(written.Overlaps)) throw Unsupported();
        var pure = FunctionalMap(source) ?? throw Unsupported();
        var mapped = ExpandMap(pure, output ? [.. operands.Take(destination)] : operands, arguments, scalars);
        if (output)
            for (int i = 0; i < mapped.Items.Length; i++)
                mapped.Items[i] = mapped.Items[i] with { Slots = [.. mapped.Items[i].Slots, operands[destination][i]] };
        // Retain every mutable opcode. Replacing writes by pure values is a separate
        // data-flow proof in FxPrivateWrites, performed independently on each side of the pipe.
        return new(source, WritableElement(source), mapped.Items);
    }
}
