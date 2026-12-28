using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class MaskedSoftmaxOracle
{
    internal const int Count = 9;
    internal const int GradientCalls = 12;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "masked and safe softmax", Count, Matches, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "masked and safe softmax derivatives", GradientCalls,
            schema => Matches(schema) && schema.Name != "_masked_softmax_backward",
            Cases, gradients: true, varySeed: true);

    private static bool Matches(LibrarySchema schema) =>
        !schema.WritesState && AtenOperations.Kind(schema) is { } kind && MaskedNormalization.Supports(kind);

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        // All active scores within each slice are equal. The fixture therefore
        // has exact probabilities even when a masked score is NaN.
        yield return Create([2, 4], 1, [1, 6, 1, 7, 8, 2, 9, 2], [0, 1, 0, 1, 1, 0, 1, 0],
            [.5f, 0, .5f, 0, 0, .5f, 0, .5f], [-.5f, 0, .5f, 0, 0, -.5f, 0, .5f]);
        yield return Create([4, 2], 0, [1, 8, 6, 2, 1, 9, 7, 2], [0, 1, 1, 0, 0, 1, 1, 0],
            [.5f, 0, 0, .5f, .5f, 0, 0, .5f], [-1, 0, 0, -1, 1, 0, 0, 1]);
        float none = schema.Name == "_safe_softmax" ? 0f : float.NaN;
        yield return Create([1, 1, 2, 4], -1, [1, float.NaN, 1, 7, 8, 2, 9, 2], [0, 1, 0, 1, 1, 1, 1, 1],
            [.5f, 0, .5f, 0, none, none, none, none], [-.5f, 0, .5f, 0, 0, 0, 0, 0]);

        TensorCase Create(int[] shape, int axis, float[] logits, byte[] excluded, float[] result, float[] slope)
        {
            var dim = new AtenInteger("dim", axis);
            var mask = new FxTensor(FxElementType.Bool, shape, excluded);
            if (schema.Name == "_safe_softmax")
            {
                for (int i = 0; i < excluded.Length; ++i)
                    if (excluded[i] == 1) logits[i] = float.NegativeInfinity;
                AtenArguments arguments = axis == 0 ? new(dim, new AtenType("dtype", ScalarType.Float32)) : new(dim);
                return new([Data(logits)], arguments, result);
            }
            if (schema.Name == "_masked_softmax")
                return new([Data(logits), mask], new(dim, new AtenInteger("mask_type", 2)), result);
            return new([Data([1, 2, 3, 4, 5, 6, 7, 8]), Data(result), mask], new(dim), slope);

            FxTensor Data(float[] values) =>
                new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        }
    }

    internal static void RejectUnsafe()
    {
        var schema = AtenOperations.Resolve("_masked_softmax", "")!;
        var sample = Cases(schema).First();
        var region = sample.Region(schema);
        var scores = sample.Inputs[0];
        Reject(() => FxGradients.Backward(region, [scores, scores, scores], [scores]));
        var tiny = new FxTensor(FxElementType.Bool, [1], [1]);
        Reject(() => FxGradients.Backward(region, [scores, tiny, scores], [scores]));
        Reject(() => FxGradients.Forward(sample.Region(AtenOperations.Resolve("_masked_softmax", "out")!)));
        Reject(() => FxGradients.Forward(sample.Region(AtenOperations.Resolve("_masked_softmax_backward", "")!)));

        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe softmax derivative accepted.");
        }
    }
}
