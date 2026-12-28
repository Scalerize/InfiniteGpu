using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ReplacementOracle
{
    internal const int Writes = 6;
    internal const int Count = Writes * 3 * 2 + 3 + 3;

    internal static bool Includes(LibrarySchema schema) =>
        AtenOperations.Kind(schema) is OperationKind.Threshold or OperationKind.AddRelu or
            OperationKind.ReplaceNonFinite or OperationKind.TensorClamp;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "value replacement and activation", Count, Includes, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        switch (AtenOperations.Kind(schema))
        {
            case OperationKind.Threshold:
            {
                var input = Float([2, 3], [-3, -.5f, -0f, .5f, 4, float.NaN]);
                yield return new([input], new(new AtenNumber("threshold", .5), new AtenInteger("value", -7)),
                    [-7, -7, -7, -7, 4, float.NaN], SignedZero: true);
                yield return new([input], new(new AtenNumber("threshold", -.5), new AtenNumber("value", -0d)),
                    [-0f, -0f, -0f, .5f, 4, float.NaN], SignedZero: true, Functional: !schema.WritesState);
                break;
            }
            case OperationKind.ReplaceNonFinite:
            {
                var input = Float([2, 3], [float.NaN, float.NegativeInfinity, -0f, 0, float.PositiveInfinity, 4]);
                yield return new([input], new(), [0, float.MinValue, -0f, 0, float.MaxValue, 4], SignedZero: true);
                yield return new([input], new(new AtenNumber("nan", -0d), new AtenNumber("neginf", -4),
                    new AtenNumber("posinf", .125)), [-0f, -4, -0f, 0, .125f, 4], SignedZero: true);
                yield return new([input], new(new AtenNone("posinf"), new AtenNumber("neginf", -0d)),
                    [0, -0f, -0f, 0, float.MaxValue, 4], SignedZero: true);
                break;
            }
            case OperationKind.TensorClamp:
                yield return new([Float([2, 3], [-4, -0f, float.NaN, 3, 7, -2]),
                        Float([3], [2, -2, 0]), Float([2, 1], [1, 5])], new(),
                    [1, -0f, float.NaN, 3, 5, 0], SignedZero: true);
                yield return new([Float([2, 3], [-1, 4, 0, 2, 1, 7]), Float([3], [-0f, float.NaN, -1]),
                        Float([3], [3, 7, float.NaN])], new(),
                    [-0f, float.NaN, float.NaN, 2, float.NaN, float.NaN], SignedZero: true);
                break;
            case OperationKind.AddRelu:
            {
                var input = Float([2, 3], [-2, -1, .5f, 1.5f, -4, 8]);
                if (pure.Overload == "Tensor")
                {
                    yield return new([input, Float([2, 3], [3, -4, .25f, 1.25f, 2, -9])], new(),
                        [1, 0, .75f, 2.75f, 0, 0], SignedZero: true);
                    yield return new([input, Float([3], [3, -4, .25f])], new(new AtenInteger("alpha", 1)),
                        [1, 0, .75f, 4.5f, 0, 8.25f], SignedZero: true);
                    var extremes = Float([2, 3], [float.MaxValue, float.MinValue, 0, -1, 2, 3]);
                    yield return new([extremes, extremes], new(), [float.MaxValue, 0, 0, 0, 4, 6], SignedZero: true);
                }
                else
                {
                    yield return new([input], new(new AtenNumber("other", .5)), [0, 0, 1, 2, 0, 8.5f]);
                    yield return new([input], new(new AtenInteger("other", -1), new AtenInteger("alpha", 1)),
                        [0, 0, 0, .5f, 0, 7]);
                }
                break;
            }
        }
    }

    internal static void RejectUnsafe()
    {
        var limited = AtenOperations.Resolve("clamp", "Tensor")!;
        var bounded = Cases(limited).First();
        Reject(limited, bounded with { Inputs = bounded.Inputs[..2] });
        Reject(limited, bounded with { Inputs = [bounded.Inputs[0], bounded.Inputs[1], Float([2], [1, 2])] });
        var add = AtenOperations.Resolve("_add_relu", "Tensor")!;
        Reject(add, Cases(add).First() with { Arguments = new(new AtenNumber("alpha", 2)) });
        foreach (float invalid in new[] { -0f, float.PositiveInfinity, float.NaN })
            Reject(add, Cases(add).First() with { Inputs = [Float([1], [invalid]), Float([1], [1])] });
        var threshold = AtenOperations.Resolve("threshold", "")!;
        Reject(threshold, Cases(threshold).First() with { Arguments = new(new AtenInteger("threshold", 0)) });
        var fill = AtenOperations.Resolve("nan_to_num", "")!;
        Reject(fill, Cases(fill).First() with { Arguments = new(new AtenNumber("nan", double.MaxValue)) });
        Reject(AtenOperations.Resolve("nan_to_num_", "")!, Cases(fill).First(), training: true);

        static void Reject(LibrarySchema schema, TensorCase fixture, bool training = false)
        {
            try { _ = FxBinding.ForExecution(fixture.Region(schema), fixture.Inputs, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe value replacement accepted.");
        }
    }

    private static FxTensor Float(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
