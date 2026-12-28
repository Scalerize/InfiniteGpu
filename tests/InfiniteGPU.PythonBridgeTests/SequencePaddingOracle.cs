using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SequencePaddingOracle
{
    internal const int Count = 16;
    internal const int GradientCalls = 16;
    internal const string Name = "pad_sequence";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(false));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "sequence padding", Count,
            schema => schema.Name == Name && !schema.WritesState, _ => Cases(false));

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "sequence padding derivatives", GradientCalls,
            schema => schema.Name == Name && !schema.WritesState, _ => Cases(true), gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases(bool gradients)
    {
        foreach (bool wide in new[] { false, true })
        foreach (bool batchFirst in new[] { false, true })
        foreach (bool left in new[] { false, true })
        {
            if (wide && gradients) continue;
            const long id = (1L << 55) + 1;
            int[] lengths = [4, 1, 2];
            int[] shape = batchFirst ? [3, 4] : [4, 3];
            var inputs = new FxTensor[3];
            long fill = batchFirst || left ? -2 : 0;
            long[] integers = Enumerable.Repeat(fill, 12).ToArray();
            float[] values = Enumerable.Repeat((float)fill, 24).ToArray();
            for (int i = 0; i < lengths.Length; ++i)
            {
                int count = lengths[i];
                var tokens = new long[count];
                var features = new float[count * 2];
                for (int j = 0; j < count; ++j)
                {
                    int t = j + (left ? 4 - count : 0);
                    int cell = batchFirst ? i * 4 + t : t * 3 + i;
                    integers[cell] = tokens[j] = id + i * 4 + j;
                    values[2 * cell] = features[2 * j] = i * 5 + j;
                    values[2 * cell + 1] = features[2 * j + 1] = j * 7 - i;
                }
                inputs[i] = wide
                    ? new(FxElementType.Int64, [count], MemoryMarshal.AsBytes(tokens.AsSpan()).ToArray())
                    : new(FxElementType.Float32, [count, 2], MemoryMarshal.AsBytes(features.AsSpan()).ToArray());
            }
            var args = fill == 0 ? new AtenArguments() :
                new AtenArguments(new AtenFlag("batch_first", batchFirst), new AtenNumber("padding_value", fill),
                    new AtenText("padding_side", left ? "left" : "right"));
            var sample = wide ? new TensorCase(inputs, args, [], shape) { Integers = integers }
                : new TensorCase(inputs, args, values, [.. shape, 2]);
            yield return sample;
            yield return sample with { Functional = true };
        }
    }
}
