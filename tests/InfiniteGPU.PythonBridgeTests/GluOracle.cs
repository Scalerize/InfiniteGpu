using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class GluOracle
{
    internal const int Count = 9;
    internal const int GradientCalls = 4;
    internal const int HigherOutputs = 2;
    internal const int HigherCalls = 12;

    internal static bool IncludesAdditional(LibrarySchema schema) =>
        AtenOperations.Kind(schema) is OperationKind.GluGradientTangent or OperationKind.RReluGradient;

    internal static void Additional(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "GLU gradient JVP and RReLU gradients", HigherCalls, IncludesAdditional, Cases);

    internal static bool Includes(LibrarySchema schema) => !schema.WritesState &&
        AtenOperations.Kind(schema) is OperationKind.Glu or OperationKind.GluGradient or OperationKind.GluTangent;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "GLU, reverse and directional derivatives", Count, Includes, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "GLU and first derivative", GradientCalls,
            schema => schema is { Name: "glu", Overload: "" },
            schema => Cases(schema).Where(sample => sample.Functional), gradients: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        if (schema.Name == "rrelu_with_noise_backward")
        {
            var gradient = Tensor([2, 2], [4, -2, 3, 1]);
            var activation = Tensor([2, 2], [-2, 0, 1, 3]);
            var noise = Tensor([2, 2], [.125f, .375f, 1, 1]);
            foreach (bool training in new[] { false, true })
            foreach (bool isResult in new[] { false, true })
                yield return new([gradient, activation, noise],
                    new(new AtenNumber("lower", .125), new AtenNumber("upper", .375),
                        new AtenFlag("training", training), new AtenFlag("self_is_result", isResult)),
                    training ? [.5f, -.75f, 3, 1] : [1, -.5f, 3, 1]);
            yield break;
        }
        if (schema.Name == "glu_backward_jvp")
        {
            foreach (bool last in new[] { false, true })
            {
                int[] full = last ? [1, 4] : [4, 1], half = last ? [1, 2] : [2, 1];
                // At zero logits sigmoid is 1/2, its slope 1/4 and its second derivative zero.
                yield return new([Tensor(full, [2, 1, 2, -1]), Tensor(half, [4, 2]),
                    Tensor(full, [2, -2, 0, 0]), Tensor(half, [2, -2]), Tensor(full, [1, 3, 1, -1])],
                    new(new AtenInteger("dim", last ? -1 : 0)), [2, -1.5f, 2, 2.5f]);
            }
            yield break;
        }
        foreach (bool last in new[] { false, true })
        {
            // The gates exercise sigmoid saturation and the nonzero slope at zero.
            int[] full = last ? [2, 4] : [4, 2], half = [2, 2];
            var input = Tensor(full, Join([2, 4, 6, 8], [0, 128, -128, 0]));
            float[] output = [1, 4, 0, 4];
            var axis = new AtenArguments(new AtenInteger("dim", last ? -1 : 0));
            if (schema.Name == "glu")
            {
                var sample = new TensorCase([input], axis, output, half);
                yield return sample;
                yield return sample with { Functional = true };
                if (last) yield return sample with { Arguments = new() };
            }
            else if (schema.Name == "glu_backward")
            {
                var seed = Tensor(half, [1, 2, -1, -2]);
                yield return new([seed, input], axis, Join([.5f, 2, 0, -1], [.5f, 0, 0, -4]), full);
            }
            else
            {
                var direction = Tensor(full, Join([1, 2, 3, 4], [2, -2, .25f, -.25f]));
                yield return new([Tensor(half, output), input, direction], axis, [1.5f, 2, 0, 1.5f]);
            }

            float[] Join(float[] a, float[] b) =>
                last ? [.. a[..2], .. b[..2], .. a[2..], .. b[2..]] : [.. a, .. b];
        }

        static FxTensor Tensor(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
