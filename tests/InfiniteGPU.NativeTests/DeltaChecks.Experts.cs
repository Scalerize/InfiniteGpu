using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class DeltaChecks
{
    private static (ExpertGeometry? Target, Dictionary<string, string[]> Groups) ConvertExperts(
        ExpertGeometry? source, string model)
    {
        var groups = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (source == null) return (null, groups);
        var target = source with
        {
            Packing = source.Packing == ExpertPacking.FusedGateUp ? source.Packing : ExpertPacking.Stacked,
            WeightSuffix = true, SparsePrefix = false
        };
        for (int layer = 0; layer < source.Pattern.Length; ++layer)
        {
            if (!source.Routed(layer)) continue;
            var expected = target.Keys(target.Prefix(layer), 0);
            string prefix = source.Prefix(layer, model);
            var original = Enumerable.Range(0, source.Stacked ? 1 : source.Count)
                .Select(id => source.Keys(prefix, id)).ToArray();
            groups.Add(expected.Gate, original.Select(k => k.Gate).ToArray());
            groups.Add(expected.Down, original.Select(k => k.Down).ToArray());
            if (expected.Up != null) groups.Add(expected.Up, original.Select(k => k.Up!).ToArray());
        }
        return (target, groups);
    }

    // Independent row permutation. The mixed projection stores all Q, K, V and gate rows
    // of one key head together. The reference checkpoint stores one matrix per operation.
    private static float[] ReadProjection(IWeights weights, string name, DeltaGeometry raw,
        bool grouped, out int rows)
    {
        const string prefix = ".linear_attn.in_proj_";
        int pos = name.IndexOf(prefix, StringComparison.Ordinal);
        if (!raw.GroupedProjections || grouped || pos < 0)
        {
            var slice = weights.Resolve(name);
            rows = checked((int)slice.Dimensions[0]);
            return ReadValues(slice);
        }

        string stem = name[..(pos + prefix.Length)];
        string role = name[stem.Length..];
        bool rates = role is "a.weight" or "b.weight";
        var matrix = weights.Resolve(stem + (rates ? "ba.weight" : "qkvz.weight"));
        var packed = ReadValues(matrix);
        int width = checked((int)matrix.Dimensions[1]);
        int repeat = raw.ValueHeads / raw.KeyHeads;
        int key = raw.Channels, value = key * repeat;
        int step = rates ? 2 * repeat : 2 * (key + value);
        rows = role switch
        {
            "a.weight" or "b.weight" => raw.ValueHeads,
            "z.weight" => raw.ValueWidth,
            "qkv.weight" => raw.ConvWidth,
            _ => throw new InvalidDataException("Unknown grouped projection.")
        };
        var result = new float[rows * width];
        for (int h = 0; h < raw.KeyHeads; h++)
        {
            void Take(int from, int to, int n) =>
                Array.Copy(packed, (step * h + from) * width, result, to * width, n * width);
            if (rates) Take(role == "a.weight" ? repeat : 0, h * repeat, repeat);
            else if (role == "z.weight") Take(2 * key + value, h * value, value);
            else
            {
                Take(0, h * key, key);
                Take(key, raw.KeyWidth + h * key, key);
                Take(2 * key, 2 * raw.KeyWidth + h * value, value);
            }
        }
        return result;
    }

    private static float[] ReadValues(WeightSlice tensor)
    {
        int elements = checked((int)(tensor.Length / (tensor.DType == "F32" ? 4 : 2)));
        using var rows = new DenseMatrixRows(tensor with { Dimensions = [1, elements] });
        var result = new float[elements];
        rows.ReadRows(0, 1, result, default);
        return result;
    }
}
