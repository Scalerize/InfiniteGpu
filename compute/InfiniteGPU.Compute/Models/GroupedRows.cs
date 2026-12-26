namespace InfiniteGPU.Compute.Models;

/// <summary>Compact description of row storage for a pipeline. Most checkpoints have
/// one format. Keep overrides only for projections with a different physical layout.</summary>
public sealed record GroupedRows(GroupedPacking Common, Dictionary<string, GroupedPacking>? Overrides)
{
    internal static GroupedRows? Create(Dictionary<string, GroupedPacking> formats)
    {
        if (formats.Count == 0) return null;
        var common = formats.Values.GroupBy(p => p).MaxBy(g => g.Count())!;
        if (common.Count() == formats.Count) return new(common.Key, null);
        return new(common.Key, formats.Where(p => p.Value != common.Key)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
    }

    internal string WeightOf(string name)
    {
        if (ByteCheckpoint.ExtraCalibration(name)) return name[..(name.LastIndexOf('.') + 1)] + "weight";
        if (!name.EndsWith(".scales", StringComparison.Ordinal) && !name.EndsWith(".biases", StringComparison.Ordinal))
            return name;
        return name[..^6] + "weight";
    }

    internal GroupedPacking Format(string weight) =>
        Overrides != null && Overrides.TryGetValue(weight, out var item) ? item : Common;

    internal Dictionary<string, TensorShape> Bind(IReadOnlyCollection<WeightSlice> tensors)
    {
        var physical = new Dictionary<string, TensorShape>(StringComparer.Ordinal);
        foreach (var t in tensors)
        {
            if (!BlockMatrixIndex.NeedsConfiguration(t)) continue;
            var format = Format(t.Name);
            if (format.Channels || format.Bits < 1 || t.Dimensions.Length is not (2 or 3))
                throw new NotSupportedException(TensorProgram.Incomplete);
            long[] shape = (long[])t.Dimensions.Clone();
            if (!format.Scaled) shape[^1] = checked(shape[^1] * 32) / format.Bits;
            var matrix = format.Physical(new(t.Name, shape));
            physical.Add(t.Name, matrix);
            foreach (var side in format.Parameters(matrix)) physical.Add(side.Name, side);
        }
        var remaining = new HashSet<string>(physical.Keys, StringComparer.Ordinal);
        foreach (var t in tensors)
        {
            if (!physical.TryGetValue(t.Name, out var expected)) continue;
            if (!remaining.Remove(t.Name)) throw new InvalidDataException(TensorProgram.Incomplete);
            t.Validate(expected);
        }
        if (remaining.Count != 0) throw new InvalidDataException("A packed projection is missing its companion tensors.");
        return physical;
    }
}
