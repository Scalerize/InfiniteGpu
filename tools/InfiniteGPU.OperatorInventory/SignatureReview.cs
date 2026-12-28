using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;

/// <summary>Structural evidence only. Neither an execution capability nor permission to drop a write.</summary>
internal sealed record SignatureReview(string Decision, string Evidence, OperationContract? Reference = null)
{
    internal const string Adapt = "Contrat de calcul à traiter";
    internal const string Variant = "Même interface de calcul";
    internal const string Source = "Production sans entrée tensorielle";
    internal const string Graph = "Sous-graphe de contrôle";
    internal const string Native = "Plateforme nommée";
    internal const string Excluded = "Hors interface de région";

    // Test the production descriptor once per type. Adding a storage type to
    // the runtime should immediately remove that structural exclusion here.
    private static readonly ScalarType[] RegionTypes = [.. Enum.GetValues<ScalarType>().Where(Available)];
    internal static readonly string RegionTypeNames = string.Join(", ", RegionTypes);
    private static readonly HashSet<string> OnnxTensors = RegionTypes.Select(type => type switch
    {
        ScalarType.Float32 => "tensor(float)",
        ScalarType.Float64 => "tensor(double)",
        _ => $"tensor({type.ToString().ToLowerInvariant()})"
    }).ToHashSet(StringComparer.Ordinal);

    private static bool Available(ScalarType type)
    {
        // A one-element vector is valid for both dense data and rank-one affine
        // parameters. A scalar would wrongly reject the latter before classifying a single row.
        // Int16 can only be carried as a structured sparsity metadata panel.
        try { _ = new TensorSpec(type, type == ScalarType.Int16 ? [64, 2, 2] : [1]); return true; }
        catch (NotSupportedException) { return false; }
    }

    // A provider segment must be a complete part of the ATen name. An argument
    // such as cudnn_enabled on a portable operation does not turn it into cuDNN.
    private static readonly HashSet<string> Providers = new(StringComparer.Ordinal)
    {
        "cudnn", "cuda", "miopen", "mkldnn", "onednn", "fbgemm", "xnnpack", "vulkan", "metal",
        "mps", "xpu", "cpu", "nnpack", "cublas", "hip", "xla", "triton"
    };

    internal static IReadOnlyDictionary<OperationSignature, SignatureReview> Classify(
        IReadOnlyList<PendingSignature> pending, IEnumerable<OperationContract> contracts)
    {
        var pure = contracts.Where(c => c.Schema is { Domain: "aten", WritesState: false, Deprecated: false } &&
            !c.HasAliases).ToLookup(c => c.Id.Name, StringComparer.Ordinal);
        var result = new Dictionary<OperationSignature, SignatureReview>();
        foreach (var item in pending)
        {
            var schema = item.Contract.Schema!;
            var review = Restriction(schema);
            if (review == null && schema is { Domain: "aten", WritesState: true })
            {
                string baseName = schema.Name.EndsWith('_') ? schema.Name[..^1] : schema.Name;
                var candidates = pure[baseName].Where(c => SameOperands(schema, c.Schema!)).Take(2).ToArray();
                if (candidates is [var match])
                {
                    string write = schema.Name != baseName ? "écriture du premier opérande" :
                        schema.Outputs.Length > 1 ? $"{schema.Outputs.Length} destinations out distinctes" : "destination out";
                    review = new(Variant, $"Arguments, attributs et résultats de calcul identiques, {write} à vérifier", match);
                }
            }
            review ??= new(Adapt, schema.Domain == "aten"
                ? "Entrée et résultat tensoriels, aucune variante fonctionnelle unique démontrée"
                : "Interface tensorielle possible, contrôler la sémantique de cette révision ONNX");
            result.Add(item.Contract.Id, review);
        }
        foreach (var row in result.Values)
            if (row.Reference != null && result.TryGetValue(row.Reference.Id, out var reference) &&
                reference.Decision != Adapt)
                throw new InvalidDataException($"Invalid reference for a pending signature: {row.Reference.Id}");
        return result;
    }

    private static SignatureReview? Restriction(LibrarySchema schema)
    {
        if (schema.Deprecated) return new(Excluded, "Schéma déclaré obsolète par la bibliothèque source");
        if (schema.Domain == "aten")
        {
            if (schema.Name == "native_norm" && LibrarySchemas.Standard.TorchVersion == "2.10.0")
                return new(Excluded, "PyTorch 2.10.0, native_functions.yaml lignes 6153–6161, tenseurs creux uniquement");
            var provider = schema.Name.Split('_', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(Providers.Contains);
            if (provider != null) return new(Native, $"Identifiant ATen contenant le segment fournisseur {provider}");
            bool input = schema.Inputs.Any(p => !p.Out && Tensor(p));
            bool output = schema.Outputs.Any(Tensor) || schema.Inputs.Any(p => p.Alias?.Write == true && Tensor(p));
            if (!input && output)
                return new(Source, schema.Inputs.Any(p => p.Out && Tensor(p))
                    ? "Destination écrite sans autre entrée Tensor, vérifier les options et l’alias"
                    : "Sortie Tensor sans entrée Tensor, vérifier la construction et ses effets");
            if (!input) return new(Excluded, "Aucun opérande ni résultat tensoriel dans le schéma ATen");
            if (!output)
                return new(Excluded, "Aucun résultat Tensor ATen ni écriture de tenseur");
            return null;
        }
        if (schema.Domain.Length == 0 && schema.Since < OnnxOperations.MinimumOpset &&
            LibrarySchemas.Standard.Onnx(new("", schema.Name, OnnxOperations.MinimumOpset)) is { } selected &&
            !ReferenceEquals(schema, selected))
            return new(Excluded, $"Révision remplacée par {selected.Since} dès l’opset minimal {OnnxOperations.MinimumOpset}");
        if (schema.Outputs.Length == 0) return new(Excluded, "Aucun résultat ONNX");
        foreach (var port in schema.Inputs.Concat(schema.Outputs))
        {
            if (port.Option != "required") continue;
            string[] types = schema.Types.TryGetValue(port.Type, out var allowed) ? allowed : [port.Type];
            if (!types.Any(OnnxTensors.Contains))
                return new(Excluded, $"Port obligatoire {port.Name} ({port.Type}) incompatible avec les types de TensorSpec ({RegionTypeNames})");
        }
        if (schema.Inputs.Length == 0)
            return new(Source, "Aucune entrée ONNX, vérifier les attributs de construction et les effets");
        if (schema.Attributes.Any(a => a.Type is "GRAPH" or "GRAPHS"))
            return new(Graph, "Attribut de graphe ONNX, préserver les branches, les captures et l’ordre des appels");
        return null;

        static bool Tensor(SchemaPort port) => port.Type.Contains("Tensor", StringComparison.Ordinal);
    }

    // Require one unambiguous counterpart. The signed ATen spelling keeps SymInt
    // distinct from int and retains default values, keyword-only markers and list arity.
    internal static bool SameOperands(LibrarySchema write, LibrarySchema pure)
    {
        if (write.Domain != "aten" || pure.Domain != "aten" || !write.WritesState || pure.WritesState ||
            write.Deprecated || pure.Deprecated || pure.Inputs.Concat(pure.Outputs).Any(p => p.Out || p.Alias != null) ||
            (write.Name.EndsWith('_') ? write.Name[..^1] : write.Name) != pure.Name)
            return false;
        if (write.Outputs.Length > 1) return SameTuple(write, pure);
        if (write.Signature == null || pure.Signature == null || write.Inputs.Length == 0 ||
            pure.Inputs.Length == 0 || !write.Attributes.AsSpan().SequenceEqual(pure.Attributes) ||
            write.Inputs.Count(p => p.Alias?.Write == true) != 1 || pure.Outputs.Length != 1 ||
            pure.Outputs[0].Type is not ("Tensor" or "List[Tensor]")) return false;
        bool output = write.Name == pure.Name;
        var destination = output ? write.Inputs[^1] : write.Inputs[0];
        if (destination.Out != output || destination.Alias?.Write != true ||
            destination.Type != pure.Outputs[0].Type) return false;
        if (destination.List)
        {
            if (write.Outputs.Length != 0) return false;
        }
        else if (write.Outputs is not [{ Alias: { Write: true } alias } result] ||
                 result with { Alias = null } != pure.Outputs[0] ||
                 !alias.Before.AsSpan().SequenceEqual(destination.Alias.Before) ||
                 !alias.After.AsSpan().SequenceEqual(destination.Alias.After)) return false;
        string args = Arguments(write.Signature);
        if (output)
        {
            if (destination.Position != write.Inputs.Length + write.Attributes.Length - 1 ||
                !write.Inputs.AsSpan()[..^1].SequenceEqual(pure.Inputs)) return false;
            int cut = args.LastIndexOf(", ", StringComparison.Ordinal);
            if (cut < 0 || !args.AsSpan(cut + 2).StartsWith("Tensor(a!)", StringComparison.Ordinal)) return false;
            args = args[..cut];
            if (args.EndsWith(", *", StringComparison.Ordinal)) args = args[..^3];
        }
        else
        {
            if (destination with { Alias = null } != pure.Inputs[0] ||
                !write.Inputs.AsSpan(1).SequenceEqual(pure.Inputs.AsSpan(1)) ||
                !args.StartsWith("Tensor(a!)", StringComparison.Ordinal)) return false;
            args = "Tensor" + args["Tensor(a!)".Length..];
        }
        return args == Arguments(pure.Signature);

    }

    // Compare the signed argument prefix before the trailing keyword-only outputs.
    // Every destination must be the sole writer of the corresponding return alias.
    // A mutable running statistic is an additional write, not a removable destination.
    private static bool SameTuple(LibrarySchema write, LibrarySchema pure)
    {
        if (write.Name != pure.Name || write.Signature == null || pure.Signature == null ||
            pure.Inputs.Length == 0 || pure.Outputs.Length != write.Outputs.Length ||
            write.Inputs.Length != pure.Inputs.Length + pure.Outputs.Length ||
            !write.Attributes.AsSpan().SequenceEqual(pure.Attributes) ||
            !write.Inputs.AsSpan()[..pure.Inputs.Length].SequenceEqual(pure.Inputs)) return false;
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        string prefix = Arguments(write.Signature);
        for (int i = write.Outputs.Length - 1; i >= 0; --i)
        {
            var destination = write.Inputs[pure.Inputs.Length + i];
            var result = write.Outputs[i];
            if (destination is not { Type: "Tensor", List: false, Nullable: false, Out: true,
                    Alias: { Write: true, Before: [var before], After: [var after] } } ||
                before != after || !aliases.Add(before) || destination.Position != pure.Inputs.Length + pure.Attributes.Length + i ||
                result with { Alias = null } != pure.Outputs[i] || result.Position != i ||
                result is not { Type: "Tensor", List: false, Nullable: false,
                    Alias: { Write: true, Before: [var read], After: [var written] } } ||
                before != read || before != written) return false;
            string suffix = $", Tensor({before}!) {destination.Name}";
            if (!prefix.EndsWith(suffix, StringComparison.Ordinal)) return false;
            prefix = prefix[..^suffix.Length];
        }
        if (prefix.EndsWith(", *", StringComparison.Ordinal)) prefix = prefix[..^3];
        return prefix == Arguments(pure.Signature);
    }

    private static string Arguments(string signature) =>
        signature[(signature.IndexOf('(') + 1)..signature.LastIndexOf(") ->", StringComparison.Ordinal)];
}
