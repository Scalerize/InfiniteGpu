namespace InfiniteGPU.Compute.Operators;

public sealed record ExternalWeight(string Name, string File, long Offset, long Bytes, string Dtype, long[] Shape);

/// <summary>Ordered description of a library's lossless transformations between storage and module state.</summary>
public sealed record WeightConversion(string[] Sources, string[] Targets, string[] Operations);

public sealed partial record CaptureManifest
{
    public ExternalWeight[]? ExternalWeights { get; init; }

    private void CheckWeights(IReadOnlyDictionary<string, ModuleTensor> state)
    {
        if (ExternalWeights == null && Capture?.WeightConversions == null) return;
        if (ExternalWeights is not { Length: <= 131072 }) throw InvalidMapping();
        var physical = new Dictionary<string, ExternalWeight>(StringComparer.Ordinal);
        foreach (var weight in ExternalWeights)
        {
            if (weight is not { Name.Length: > 0 and <= 4096, File.Length: > 0 and <= 1024, Shape.Length: <= 64,
                    Offset: >= 8, Bytes: > 0 } || weight.Offset > long.MaxValue - weight.Bytes ||
                !physical.TryAdd(weight.Name, weight)) throw InvalidMapping();
            _ = ValueShape.Parse(weight.Dtype);
            _ = Elements(weight.Shape);
        }
        if (Capture?.WeightConversions is not { } conversions) return;
        if (conversions.Length > physical.Count || Mode != "inference" && TrainingArtifacts?.Frozen == null ||
            Source.Kind is not ("transformers" or "diffusers"))
            throw InvalidMapping();

        var used = new HashSet<ModuleTensor>(ReferenceEqualityComparer.Instance);
        foreach (var change in conversions)
        {
            if (change is not { Sources.Length: > 0 and <= 131072, Targets.Length: > 0 and <= 131072,
                    Operations.Length: > 0 and <= 32 } || change.Operations.Any(op =>
                    op is not ("Chunk" or "MergeModulelist" or "Concatenate" or "Transpose")))
                throw InvalidMapping();
            string? type = null;
            long count = 0;
            foreach (var source in change.Sources)
            {
                if (source == null || !physical.Remove(source, out var item)) throw InvalidMapping();
                type ??= item.Dtype;
                long elements = Elements(item.Shape);
                if (type != item.Dtype || count > long.MaxValue - elements) throw InvalidMapping();
                count += elements;
            }
            foreach (var target in change.Targets)
            {
                if (target == null || !state.TryGetValue(target, out var parameter) || !parameter.Persistent ||
                    parameter.Dtype != type || !used.Add(parameter) ||
                    (count -= Elements(parameter.Shape.Select(d => d.Size!.Value))) < 0) throw InvalidMapping();
            }
            if (count != 0) throw InvalidMapping();
        }
    }

    private static long Elements(IEnumerable<long> dimensions)
    {
        long elements = 1;
        foreach (long axis in dimensions)
        {
            if (axis < 1 || elements > long.MaxValue / axis) throw InvalidMapping();
            elements *= axis;
        }
        return elements;
    }

    private static InvalidDataException InvalidMapping() =>
        new("The stored tensors do not match the captured module state.");
}
