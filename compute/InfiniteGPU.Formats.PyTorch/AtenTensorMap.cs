using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>One ATen invocation per element, retaining the pinned source contract and any write.</summary>
public sealed record AtenTensorMap(LibrarySchema Source, LibrarySchema Element, AtenMapItem[] Items);
public sealed record AtenMapItem(int[] Slots, AtenArguments Arguments);

public static partial class AtenOperations
{
    public const int MaximumMapLength = 64;
    private const string MapPrefix = "_foreach_";

    private static void RegisterMaps(Dictionary<(string, string), OperationKind> entries)
    {
        foreach (var name in new[] { "abs", "acos", "asin", "atan", "ceil", "cos", "cosh", "erf", "erfc", "exp", "floor",
            "expm1", "frac", "log", "log10", "log1p", "log2", "max", "neg", "reciprocal", "round", "rsqrt", "sigmoid", "sign", "sin",
            "sinh", "sqrt", "tan", "tanh", "trunc", "lgamma" }) Register(name, "");
        foreach (var name in new[] { "add", "clamp_max", "clamp_min", "div", "lerp", "maximum", "minimum", "mul", "pow", "sub" })
        {
            Register(name, "List");
            Register(name, "Scalar");
            Register(name, "ScalarList");
        }
        foreach (var name in new[] { "addcmul", "addcdiv" })
        {
            Register(name, "Scalar");
            Register(name, "ScalarList");
            Register(name, "Tensor");
        }
        Register("pow", "ScalarAndTensor");
        Register("zero", "");
        Register("copy", "");
        foreach (var name in new[] { "add", "mul", "div" }) Register(name, "Tensor");
        Register("norm", "Scalar");

        void Register(string name, string overload)
        {
            var element = ElementSignature(name, overload);
            var kind = entries[element];
            entries.Add((MapPrefix + name, overload), kind);
            // Reverse power has no writable first argument. Reductions have
            // explicit scalar outputs only and must never mutate their input.
            if (overload == "ScalarAndTensor") return;
            if (name is not ("max" or "norm") && entries.ContainsKey(WritableSignature(element, false)))
                entries.Add((MapPrefix + name + "_", overload), kind);
            if (entries.ContainsKey(WritableSignature(element, true)))
                entries.Add((MapPrefix + name, overload == "" ? "out" : overload + "_out"), kind);
        }
    }

    private static (string Name, string Overload) ElementSignature(string name, string overload) => overload switch
    {
        "" => (name, ""),
        "List" when name is "maximum" or "minimum" => (name, ""),
        "List" => (name, name == "pow" ? "Tensor_Tensor" : "Tensor"),
        "Tensor" when name is "add" or "mul" or "div" => (name, "Tensor"),
        "Tensor" when name is "addcmul" or "addcdiv" => (name, ""),
        "ScalarAndTensor" => ("pow", "Scalar"),
        "Scalar" or "ScalarList" => name switch
        {
            "norm" => ("linalg_vector_norm", ""),
            "addcmul" or "addcdiv" => (name, ""),
            "maximum" or "clamp_min" => ("clamp_min", ""),
            "minimum" or "clamp_max" => ("clamp_max", ""),
            "pow" => ("pow", "Tensor_Scalar"),
            _ => (name, "Scalar")
        },
        _ => throw Unsupported()
    };

    /// <summary>A single tensor shared by every list element. Its rank is checked at FX binding.</summary>
    public static bool HasSharedScalar(LibrarySchema schema) =>
        schema.Name is ("_foreach_add" or "_foreach_add_" or "_foreach_div" or "_foreach_div_" or
            "_foreach_mul" or "_foreach_mul_") && schema.Overload is "Tensor" or "Tensor_out";

    public static bool HasScaleVector(LibrarySchema schema) =>
        schema.Name is ("_foreach_addcmul" or "_foreach_addcmul_" or "_foreach_addcdiv" or "_foreach_addcdiv_") &&
        schema.Overload is "Tensor" or "Tensor_out";

    public static AtenBinding BindScaledElement(LibrarySchema source, LibrarySchema element, TensorSpec[] inputs,
        int lane, int count)
    {
        if (!HasScaleVector(source) || !IsMapElement(source, element) || Kind(source) is not { } kind ||
            count is < 1 or > MaximumMapLength || (uint)lane >= count || inputs is not [_, _, _, _]) throw Invalid();
        if (inputs.Any(t => t.Type != ScalarType.Float32)) throw Unsupported();
        var op = new ScaledAddition(kind, scaleSlot: lane, scaleCount: count);
        return new(op, [0, 1, 2, 3], [], RegionShapes.Infer(op, inputs));
    }

    public static bool IsMap(LibrarySchema schema) =>
        schema.Name.StartsWith(MapPrefix, StringComparison.Ordinal) &&
        schema.Inputs.Length > 0 && schema.Inputs.All(p => p is { Type: "List[Tensor]", List: true } ||
            HasSharedScalar(schema) && p is { Position: 1, Name: "other", Type: "Tensor", List: false, Alias: null } ||
            HasScaleVector(schema) && p is { Position: 3, Name: "scalars", Type: "Tensor", List: false, Alias: null }) &&
        (schema.WritesState ? schema is { Mutable: true, Outputs.Length: 0 } :
            schema.Outputs is [{ Type: "List[Tensor]", List: true, Alias: null, Out: false }] &&
            schema.Inputs.All(p => !p.Out && p.Alias == null));

    public static bool IsMapElement(LibrarySchema source, LibrarySchema element)
    {
        if (!IsMap(source) || Kind(source) is not { } kind || Kind(element) != kind) return false;
        if (source.WritesState) return ReferenceEquals(WritableElement(source), element);
        return ElementSignature(source.Name[MapPrefix.Length..], source.Overload) == (element.Name, element.Overload);
    }

    /// <summary>
    /// Expand a tensor-list operation before crossing the execution boundary. Element
    /// shapes may differ and are checked by BindCall for each pair at execution time.
    /// A scalar list is consumed here, never encoded as an unbounded wire attribute.
    /// </summary>
    public static AtenTensorMap ExpandMap(LibrarySchema schema, IReadOnlyList<int[]> operands,
        AtenArguments arguments, IReadOnlyList<AtenArgument>? scalars = null)
    {
        if (Kind(schema) is not { } kind || !IsMap(schema)) throw Unsupported();
        if (operands == null || operands.Count != schema.Inputs.Length || arguments?.Values == null ||
            operands[0] is not { Length: > 0 and <= MaximumMapLength } first)
            throw Invalid();
        bool vector = HasScaleVector(schema);
        int sharedPort = HasSharedScalar(schema) ? 1 : vector ? 3 : -1;
        for (int port = 0; port < operands.Count; port++)
            if (operands[port] is not { } list || list.Length != (port == sharedPort ? 1 : first.Length) ||
                list.Any(i => i < 0)) throw Invalid();
        if (schema.WritesState) return ExpandMapWrite(schema, operands, arguments, scalars);
        string name = schema.Name[MapPrefix.Length..];
        var (op, overload) = ElementSignature(name, schema.Overload);
        if (Resolve(op, overload) is not { WritesState: false, Outputs: [{ Alias: null }] } element ||
            Kind(element) != kind || element.Inputs.Length + (vector ? 1 : 0) != schema.Inputs.Length) throw Unsupported();

        if (schema.Overload == "ScalarList")
        {
            if (arguments.Values.Length != 0 || scalars == null || scalars.Count != first.Length ||
                schema.Attributes is not [{ Name: var key, List: true, Type: "List[number]" }] ||
                scalars.Any(s => s?.Name != key)) throw Invalid();
        }
        else
        {
            if (scalars != null) throw Invalid();
            arguments.Validate(schema);
            // Both list addition/subtraction and vector norm have reviewed defaults only.
            if (arguments.Number("alpha", 1) != 1 || arguments.Number("ord", 2) != 2 ||
                arguments.Flag("non_blocking")) throw Unsupported();
        }

        var items = new AtenMapItem[first.Length];
        for (int i = 0; i < items.Length; i++)
        {
            AtenArguments values = new();
            if (name != "norm" && (scalars != null || arguments.Values.Length != 0) &&
                schema.Overload is "ScalarList" or "Scalar" or "ScalarAndTensor")
            {
                string key = (op, overload) switch
                {
                    ("clamp_min", _) => "min",
                    ("clamp_max", _) => "max",
                    ("pow", "Scalar") => "self",
                    ("pow", _) => "exponent",
                    ("addcmul" or "addcdiv", _) => "value",
                    ("lerp", _) => "weight",
                    _ => "other"
                };
                var literal = scalars == null ? arguments.Values.Single() : scalars[i];
                _ = FloatLiteral(literal);
                values = new(literal switch
                {
                    AtenNumber n => new AtenNumber(key, n.Value),
                    AtenInteger n => new AtenInteger(key, n.Value),
                    _ => throw Unsupported()
                });
            }
            values.Validate(element);
            items[i] = new([.. operands.Select((list, port) => list[port == sharedPort ? 0 : i])], values);
        }
        return new(schema, element, items);
    }
}
