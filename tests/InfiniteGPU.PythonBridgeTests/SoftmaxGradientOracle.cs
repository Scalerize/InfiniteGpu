using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SoftmaxGradientOracle
{
    internal const int Writes = 2;
    internal const int Count = 4 * 3;

    internal static bool Includes(LibrarySchema schema) =>
        AtenOperations.Kind(schema) is OperationKind.SoftmaxGradient or OperationKind.LogSoftmaxGradient;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "softmax backward", Count, Includes, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool log = AtenOperations.Kind(schema) == OperationKind.LogSoftmaxGradient;
        float[] upstream = [1, -2, 3, -4, 2, 4, 0, -6];
        foreach (int axis in new[] { -1, 0, 1 })
        {
            float[] p = axis == 0 ? [.5f, 1, .5f, 0, .5f, 0, .5f, 1] :
                [.25f, .25f, .25f, .25f, .5f, 0, .25f, .25f];
            // Deliberately form the full Jacobian rather than reusing the reduced formula.
            int width = axis == 0 ? 2 : 4, stride = axis == 0 ? 4 : 1;
            var expected = new float[p.Length];
            for (int i = 0; i < p.Length; ++i)
            {
                int start = axis == 0 ? i % 4 : i / 4 * 4;
                for (int k = 0; k < width; ++k)
                {
                    int j = start + stride * k;
                    expected[i] += upstream[j] * ((i == j ? 1 : 0) - p[i]) * (log ? 1 : p[j]);
                }
            }
            yield return new([Tensor(upstream), Tensor(log ? Array.ConvertAll(p, value => MathF.Log(value)) : p)],
                new(new AtenInteger("dim", axis), new AtenType("input_dtype", ScalarType.Float32)), expected);
        }

        static FxTensor Tensor(float[] data) =>
            new(FxElementType.Float32, [2, 4], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
    }

    internal static void RejectUnsafe()
    {
        foreach (string op in new[] { "_softmax_backward_data", "_log_softmax_backward_data" })
        {
            var schema = AtenOperations.Resolve(op, "")!;
            var sample = Cases(schema).First();
            var type = new AtenType("input_dtype", ScalarType.Float32);
            Reject(schema, sample with { Arguments = new(new AtenInteger("dim", -3), type) });
            Reject(schema, sample with { Arguments = new(new AtenInteger("dim", 2), type) });
            Reject(schema, sample with { Arguments = new(new AtenInteger("dim", 0)) });
            Reject(schema, sample with { Arguments = new(new AtenInteger("dim", 1), type with { Value = ScalarType.Int64 }) });
            Reject(schema, sample with { Inputs = [sample.Inputs[0], sample.Inputs[1] with { Shape = [4, 2] }] });
            Reject(AtenOperations.Resolve(op, "out")!, sample, true);
        }

        static void Reject(LibrarySchema schema, TensorCase fixture, bool training = false)
        {
            try { _ = FxBinding.ForExecution(fixture.Region(schema), fixture.Inputs, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("A softmax gradient bypassed a type, write or shape check.");
        }
    }
}
