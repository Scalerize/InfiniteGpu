using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SampleLossOracle
{
    internal const int Count = 79;
    internal const int Writes = 3;
    internal const int GradientCalls = 18;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "sample loss", Count,
            schema => AtenOperations.Kind(schema) is OperationKind kind && SampleLoss.Supports(kind), Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "binary loss derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Name is "soft_margin_loss" or "binary_cross_entropy_with_logits",
            schema => Cases(schema).Where(x => x.Functional), gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        int[] matrix = [2, 2];
        int[] vector = [4];
        var zero = Data(matrix, 0, 0, 0, 0);
        var label = Data(matrix, 1, -1, 1, 0);
        var sign = Data(matrix, 1, -1, 0, 1);
        var negative = Data(matrix, 0, -.5f, -1, -2);
        float log2 = MathF.Log(2);
        for (int mode = 0; mode < (schema.WritesState ? 1 : 3); ++mode)
        {
            var reduction = new AtenInteger("reduction", mode);
            foreach (var sample in Samples())
            {
                yield return sample;
                if (!schema.WritesState && schema.Name != "soft_margin_loss_backward")
                    yield return sample with { Functional = true };
            }

            IEnumerable<TensorCase> Samples()
            {
                switch (schema.Name)
                {
                    case "binary_cross_entropy_with_logits":
                        yield return Values([zero, Data(matrix, 0, .5f, .75f, 1)], [log2, log2, log2, log2]);
                        if (!schema.WritesState)
                            yield return Values([Data(matrix, 120, -120, 120, -120), Data(matrix, 1, 0, 0, 1)],
                                [0, 0, 120, 120]);
                        break;
                    case "soft_margin_loss":
                        yield return Values([Data(matrix, 0, 0, 0, 2), label], [log2, log2, log2, log2]);
                        break;
                    case "soft_margin_loss_backward":
                        var seed = mode == 0 ? Data(matrix, 1, 2, -3, 4) : Data([], 2);
                        float scale = mode == 1 ? .25f : 1;
                        yield return new([seed, zero, label], new(reduction),
                            mode == 0 ? [-.5f, 1, 1.5f, 0] : [-scale, scale, -scale, 0], matrix);
                        break;
                    case "hinge_embedding_loss":
                        yield return Values([sign, label], [1, 1.5f, 0, 1], new AtenNumber("margin", .5));
                        break;
                    case "margin_ranking_loss":
                        yield return Values([sign, Data(matrix, 0, 0, 1, -1), Data(matrix, 1, 1, -1, 0)],
                            [0, 1.5f, 0, .5f], new AtenNumber("margin", .5));
                        break;
                    case "kl_div":
                        yield return Values([negative, Data(matrix, 0, 1, 1, 0)], [0, .5f, 1, 0]);
                        yield return Values([negative, zero], [0, .5f, 1, 2], new AtenFlag("log_target", true));
                        break;
                    case "poisson_nll_loss":
                        var targets = Data(matrix, 0, 1, .5f, 0);
                        foreach (bool log in new[] { false, true })
                        {
                            float value = log ? 1 : .75f;
                            yield return Values([log ? zero : Data(matrix, .75f, .75f, .75f, .75f), targets],
                                [value, value, value, value], new AtenFlag("log_input", log),
                                new AtenFlag("full", log), new AtenNumber("eps", .25));
                        }
                        break;
                    case "cosine_embedding_loss":
                        yield return Values([Data([4, 2], 1, 0, 2, 0, 0, 0, 1, 0),
                            Data([4, 2], -1, 0, 1, 0, 1, 0, 0, 1), Data(vector, 1, -1, 1, 0)],
                            [2, .75f, 1, 0], new AtenNumber("margin", .25));
                        break;
                    case "triplet_margin_loss":
                        foreach (bool swap in new[] { false, true })
                            yield return Values([Data(matrix, 0, 0, 1, 1), Data(matrix, 3, 4, 1, 3), Data(matrix, 6, 8, 1, 2)],
                                [swap ? 1 : 0, 2], new AtenInteger("p", 2), new AtenNumber("eps", 0),
                                new AtenFlag("swap", swap));
                        break;
                    default: throw new InvalidDataException("A sample loss is missing an oracle.");
                }
            }

            TensorCase Values(FxTensor[] inputs, float[] items, params AtenArgument[] options)
            {
                int[] shape = schema.Name is "triplet_margin_loss" or "cosine_embedding_loss" ? [items.Length] : matrix;
                float[] output = mode switch { 0 => items, 1 => [items.Average()], _ => [items.Sum()] };
                return new(inputs, new([reduction, .. options]), output, mode == 0 ? shape : []);
            }
        }
        if (schema is { Name: "soft_margin_loss", WritesState: false })
            yield return new([Data(matrix, 120, -120, 120, -120), Data(matrix, 1, 1, -1, -1)],
                new(new AtenInteger("reduction", 0)), [0, float.PositiveInfinity, float.PositiveInfinity, 0]);
    }

    private static FxTensor Data(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
