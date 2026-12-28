using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class AverageGradientOracle
{
    internal const int Count = 8;
    internal const int GradientCalls = 28;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "average pooling backward", Count,
            // BlockedLayoutOracle supplies the MKLDNN inputs and checks both backward overloads.
            schema => !schema.WritesState && !AtenOperations.IsBlockedLayout(schema.Name) &&
                AtenOperations.Kind(schema) == OperationKind.AveragePoolGradient, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "average pooling derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Name is "avg_pool2d" or "avg_pool3d" or
                "_adaptive_avg_pool2d" or "_adaptive_avg_pool3d" or "adaptive_avg_pool2d" or "adaptive_avg_pool3d",
            Cases, gradients: true, varySeed: true);

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool reverse = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        bool global = schema.Name.Contains("adaptive", StringComparison.Ordinal);
        string name = reverse ? schema.Name[..^"_backward".Length] : schema.Name;
        int rank = name[^2] - '0';
        int[] source = rank == 2 ? [1, 1, 2, 4] : [1, 1, 2, 2, 4];
        yield return Create(0, true);
        if (!reverse && !name.StartsWith('_')) yield return Create(0, true) with { Functional = true };
        if (!global)
        {
            yield return Create(1, false);
            yield return Create(1, true);
        }

        TensorCase Create(int pad, bool include)
        {
            int step = pad == 0 ? 2 : 1;
            int[] target = [1, 1, .. source.Skip(2).Select(n => global ? 1 : (n + 2 * pad - 2) / step + 1)];
            var args = new List<AtenArgument>();
            if (global)
            {
                if (!reverse) args.Add(AxisList("output_size", 1));
            }
            else
            {
                args.Add(AxisList("kernel_size", 2));
                if (reverse || pad != 0)
                {
                    args.Add(AxisList("stride", step));
                    args.Add(AxisList("padding", pad));
                    args.Add(new AtenFlag("ceil_mode", false));
                    args.Add(new AtenFlag("count_include_pad", include));
                    args.Add(new AtenNone("divisor_override"));
                }
            }
            float[] x = [.. Enumerable.Range(1, source.Aggregate(1, (a, b) => a * b)).Select(n => (float)n)];
            float[] g = [.. Enumerable.Range(1, target.Aggregate(1, (a, b) => a * b)).Select(n => (float)(n - 2))];
            var result = new float[reverse ? x.Length : g.Length];
            // Deliberately enumerate original cells and test membership rather
            // than using the transposed-convolution implementation under test.
            for (int j = 0; j < g.Length; ++j)
            {
                var cells = Enumerable.Range(0, x.Length).Where(i => Includes(i, j)).ToArray();
                int divisor = global || !include ? cells.Length : 1 << rank;
                foreach (int i in cells)
                    if (reverse) result[i] += g[j] / divisor;
                    else result[j] += x[i] / divisor;
            }
            var values = Data(source, x);
            return new(reverse ? [Data(target, g), values] : [values], new([.. args]), result,
                reverse ? source : target);

            bool Includes(int i, int j)
            {
                if (global) return true;
                for (int axis = rank + 1; axis >= 2; --axis)
                {
                    int offset = i % source[axis] + pad - j % target[axis] * step;
                    if (offset is < 0 or >= 2) return false;
                    i /= source[axis];
                    j /= target[axis];
                }
                return true;
            }
        }

        AtenIntegers AxisList(string key, int value) => new(key, [.. Enumerable.Repeat((long)value, rank)]);
        static FxTensor Data(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
