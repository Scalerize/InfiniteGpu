using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class MembershipOracle
{
    internal const int Count = 12;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "set membership", Count,
            schema => !schema.WritesState && schema.Name == "isin", Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        const long id = (1L << 55) + 1;
        foreach (bool invert in new[] { false, true })
        foreach (bool wide in new[] { false, true })
        {
            long[] integers = [id - 1, id, id + 1, long.MinValue, 0, long.MaxValue];
            long[] keys = [long.MaxValue, id, 0, id];
            float[] values = [float.NaN, 3f, float.PositiveInfinity, -0f, 4f, -2f];
            float[] candidates = [0f, 3f, float.NaN, 3f];
            var x = wide ? Longs([2, 3], integers) : Floats([2, 3], values);
            var y = wide ? Longs([2, 2], keys) : Floats([2, 2], candidates);
            var args = new List<AtenArgument> { new AtenFlag("invert", invert) };
            byte Flag(bool found) => found != invert ? (byte)1 : (byte)0;
            FxTensor[] input;
            byte[] expected;
            int[] shape = x.Shape;
            switch (schema.Overload)
            {
                case "Tensor_Tensor":
                    input = [x, y];
                    expected = wide ? [.. integers.Select(t => Flag(keys.Contains(t)))]
                        : [.. values.Select(t => Flag(candidates.Any(c => c == t)))];
                    break;
                case "Tensor_Scalar":
                    input = [x];
                    args.Add(new AtenInteger("test_element", wide ? id : 3));
                    expected = wide ? [.. integers.Select(t => Flag(t == id))] : [.. values.Select(t => Flag(t == 3))];
                    break;
                case "Scalar_Tensor":
                    input = [y];
                    args.Add(new AtenInteger("element", wide ? id - 1 : 3));
                    shape = [];
                    expected = [Flag(!wide)];
                    break;
                default: throw new InvalidDataException("Unexpected membership overload.");
            }
            yield return new(input, new([.. args]), [], shape) { Flags = expected };
        }

        static FxTensor Longs(int[] shape, long[] values) =>
            new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static FxTensor Floats(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
