using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class GatherGradientOracle
{
    internal const int Count = 22;
    internal const int GradientCalls = 30;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "lookup backward", Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) is OperationKind.GatherGradient or
                OperationKind.GatherElementsGradient or OperationKind.EmbeddingBagGradient, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "lookup derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Overload == "" &&
                schema.Name is "embedding" or "index_select" or "gather" or "take_along_dim",
            Cases, gradients: true, varySeed: true);

    internal static TensorCase BagAdjoint(string name, bool endEmpty = false)
    {
        int[] matrix = [3, 2];
        var gradient = Data(matrix, [2, 6, 4, 8, 6, -4]);
        var ids = Index([3], endEmpty ? [0, 1, 1] : [1, 1, 2]);
        var groups = Index([3], endEmpty ? [0, 1, 1] : [0, 0, 2]);
        var offsets = Index([3], endEmpty ? [0, 1, 3] : [0, 2, 2]);
        if (name == "_embedding_bag_per_sample_weights_backward")
            return new([gradient, Data(matrix, [1, 2, 4, -2, 3, 5]), ids, offsets, groups],
                new(new AtenInteger("mode", 0)), endEmpty ? [14, 0, 0] : [-4, -4, -2], [3]);
        var counts = Index([3], endEmpty ? [1, 2, 0] : [2, 0, 1]);
        var args = new List<AtenArgument> { new AtenInteger("num_weights", 3),
            new AtenFlag("scale_grad_by_freq", false), new AtenInteger("mode", 1) };
        bool common = name == "_embedding_bag_backward";
        if (common) args.Add(new AtenFlag("sparse", false));
        return new(common ? [gradient, ids, offsets, groups, counts, counts] : [gradient, ids, groups, counts, counts],
            new([.. args]),
            endEmpty ? [2, 6, 4, 8, 0, 0] : [0, 0, 2, 6, 6, -4], matrix);
    }

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        if (AtenOperations.Kind(schema) == OperationKind.EmbeddingBagGradient)
        {
            yield return BagAdjoint(schema.Name);
            yield return BagAdjoint(schema.Name, true);
            yield break;
        }
        if (schema.Name == "cummaxmin_backward")
        {
            int[] matrix = [2, 3];
            var sample = Data(matrix, [1, 1, 2, 2, 1, 0]);
            var incoming = Data(matrix, [1, 2, 3, 4, 5, 6]);
            yield return new([incoming, sample, Index(matrix, [0, 1, 2, 0, 0, 0])],
                new(new AtenInteger("dim", -1)), [1, 2, 3, 15, 0, 0]);
            yield return new([incoming, sample, Index(matrix, [0, 0, 0, 1, 1, 0])],
                new(new AtenInteger("dim", 0)), [1, 2, 9, 4, 5, 0]);
            yield break;
        }
        bool reverse = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        if (schema.Name.StartsWith("embedding", StringComparison.Ordinal))
        {
            foreach (bool padded in new[] { false, true })
            foreach (bool scaled in new[] { false, true })
            {
                var sample = Table(schema.Name, reverse, padded, scaled);
                yield return sample;
                if (!reverse) yield return sample with { Functional = true };
            }
            yield return Table(schema.Name, reverse, false, true, scalar: true);
            yield break;
        }

        bool select = schema.Name.StartsWith("index_select", StringComparison.Ordinal);
        foreach (bool columns in new[] { false, true })
        {
            int rows = columns ? 2 : 3, width = columns ? 3 : 2;
            int[] shape = [rows, width];
            long[] ids = select ? [2, 0, 2, 1] : columns ? [2, 0, 2, 1, 1, 1, 0, 1] : [1, 0, 1, 2, 0, 1, 2, 2];
            int[] selected = columns ? [rows, 4] : [4, width];
            var index = Index(select ? [4] : selected, ids);
            float[] table = [1, 5, 6, -8, 3, 4], updates = [3, -1, 5, 7, 9, -6, 2, 4];
            var result = new float[reverse ? table.Length : updates.Length];
            for (int i = 0; i < updates.Length; ++i)
            {
                int row = i / selected[1], column = i % selected[1];
                int id = (int)ids[select ? columns ? column : row : i];
                int slot = columns ? row * width + id : id * width + column;
                if (reverse) result[slot] += updates[i];
                else result[i] = table[slot];
            }
            var dim = new AtenInteger("dim", columns ? -1 : 0);
            var data = Data(shape, table);
            var slope = Data(selected, updates);
            if (!reverse) yield return new([data, index], new(dim), result, selected);
            else if (select) yield return new([slope, index], new(new AtenIntegers("self_sizes", [rows, width]), dim),
                result, shape);
            else yield return new([slope, data, index], new(dim, new AtenFlag("sparse_grad", false)), result, shape);
        }
    }

    private static TensorCase Table(string name, bool reverse, bool padded, bool scaled, bool scalar = false)
    {
        int[] shape = [4, 2];
        long[] ids = scalar ? [2] : [2, 1, 3, 1, 3, 2];
        int[] selected = scalar ? [2] : [2, 3, 2];
        var index = Index(scalar ? [] : [2, 3], ids);
        float[] table = [1, 5, 6, -8, 3, 4, -2, 10];
        float[] slope = [.. Enumerable.Range(1, ids.Length * 2).Select(i => (float)(i - 5))];
        int padding = padded ? 1 : -1;
        var result = new float[reverse ? table.Length : slope.Length];
        for (int token = 0; token < ids.Length; ++token)
        {
            int row = (int)ids[token];
            int count = scaled ? ids.Count(i => i == row) : 1;
            for (int channel = 0; channel < 2; ++channel)
            {
                int cell = token * 2 + channel;
                if (!reverse) result[cell] = table[row * 2 + channel];
                else if (row != padding) result[row * 2 + channel] += slope[cell] / count;
            }
        }
        var args = new List<AtenArgument>();
        if (reverse) args.Add(new AtenInteger("num_weights", 4));
        if (reverse || padded) args.Add(new AtenInteger("padding_idx", padding));
        if (reverse || scaled) args.Add(new AtenFlag("scale_grad_by_freq", scaled));
        if (name == "embedding_backward") args.Add(new AtenFlag("sparse", false));
        return new([reverse ? Data(selected, slope) : Data(shape, table), index], new([.. args]),
            result, reverse ? shape : selected);
    }

    private static FxTensor Data(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor Index(int[] shape, long[] values) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
