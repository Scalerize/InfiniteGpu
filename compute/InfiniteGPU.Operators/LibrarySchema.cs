namespace InfiniteGPU.Compute.Operators;

public sealed record AliasInfo(string[] Before, string[] After, bool Write);
public sealed record SchemaPort(string Name, string Type, string Option, int Position, int MinArity = 0,
    AliasInfo? Alias = null, bool Nullable = false, bool List = false, bool Homogeneous = true, bool Out = false);
public sealed record SchemaAttribute(string Name, string Type, bool Required, bool HasDefault, string? Default = null,
    int? Position = null, bool KeywordOnly = false, bool Nullable = false, bool List = false, int? Arity = null);

/// <summary>Source signature. Applicability of an execution kernel or a placement rule is a separate decision.</summary>
public sealed record LibrarySchema(string Dialect, string Domain, string Name, string Overload, int? Since,
    bool Deprecated, bool Mutable, SchemaPort[] Inputs, SchemaPort[] Outputs, SchemaAttribute[] Attributes,
    Dictionary<string, string[]> Types, string? Signature = null)
{
    public bool WritesState => Mutable || Inputs.Any(p => p.Alias?.Write == true);

    public void CheckCall(IReadOnlyList<string> inputs, IReadOnlyList<string> outputs, IEnumerable<string> attributes)
    {
        if (Dialect != "onnx") throw new InvalidOperationException("Expected an ONNX signature.");
        CheckPorts(Inputs, inputs);
        CheckPorts(Outputs, outputs);
        HashSet<string>? names = null;
        foreach (var attribute in attributes)
        {
            names ??= new(StringComparer.Ordinal);
            if (!names.Add(attribute)) throw new InvalidDataException($"Duplicate attribute on {Name}.");
        }
        foreach (var attr in Attributes)
            if (attr.Required && names?.Contains(attr.Name) != true)
                throw new InvalidDataException($"{Name} requires the {attr.Name} attribute.");
    }

    private void CheckPorts(SchemaPort[] ports, IReadOnlyList<string> values)
    {
        foreach (var port in ports)
        {
            if (port.Option == "variadic")
            {
                if (values.Count < port.Position + port.MinArity)
                    throw new InvalidDataException($"Insufficient arguments for {Name}.");
                return;
            }
            if (port.Option == "required" &&
                (port.Position >= values.Count || string.IsNullOrEmpty(values[port.Position])))
                throw new InvalidDataException($"{Name} requires the {port.Name} tensor.");
        }
        if (values.Count > ports.Length) throw new InvalidDataException($"Unexpected argument for {Name}.");
    }
}
