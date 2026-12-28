using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class MetricOracle
{
    internal const int Count = 28;
    internal const int GradientCalls = 6;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "vector metrics", Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) is OperationKind kind && VectorMetric.Supports(kind),
            Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "distance derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Name is "cdist" or "pdist", Differentiable, gradients: true, varySeed: true);

    internal static void RejectProductGradient()
    {
        var call = new FxAtenCall("cdist", "", [0, 1], new(new AtenInteger("compute_mode", 1)));
        var region = new FxRegion(0, 2, [new(FxOp.Aten, 0, Call: call)], [2]);
        var a = Data([2, 1], 0, 1);
        var bound = FxBinding.ForExecution(FxGradients.Forward(region), [a, a], 4096, true, default);
        try { FxGradients.CheckBackwardBudget(region, bound); }
        catch (NotSupportedException) { return; }
        throw new InvalidDataException("A product gradient used the direct distance derivative.");
    }

    private static IEnumerable<TensorCase> Differentiable(LibrarySchema schema)
    {
        var left = Data([3, 2], 0, 0, 2, 0, 0, 0);
        if (schema.Name == "pdist")
            yield return new([left], new(), [2, 0, 2], [3]);
        else
        {
            var right = Data([2, 2], 0, 0, 4, 0);
            yield return new([left, right], new(), [0, 4, 2, 2, 0, 4]);
            yield return new([left with { Shape = [1, 3, 2] }, right with { Shape = [1, 2, 2] }],
                new(new AtenInteger("compute_mode", 2)), [0, 4, 2, 2, 0, 4], [1, 3, 2], Functional: true);
        }
    }

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        var left = Data([3, 2], 0, 0, 3, 0, 0, 4);
        var right = Data([2, 2], 0, 0, 3, 4);
        float[] distances = [0, 5, 3, 4, 4, 3];
        var p = new AtenInteger("p", 2);
        var args = new AtenArguments(p, new AtenInteger("compute_mode", 2));
        switch (schema.Name)
        {
            case "dist":
                yield return new([Data([2], 0, 0), Data([2], 3, 4)], new(), [5], []);
                yield return new([left, left], new(p), [0], []);
                break;
            case "pairwise_distance":
                foreach (bool keep in new[] { false, true })
                    yield return new([Data([2, 2], 0, 0, 0, 0), Data([2, 2], -2, -3, 1, -1)],
                        new(p, new AtenNumber("eps", 1), new AtenFlag("keepdim", keep)), [5, 2],
                        keep ? [2, 1] : [2], Functional: keep);
                break;
            case "cosine_similarity":
                yield return new([Data([3, 2], 1, 0, 0, 0, 0, -1), Data([3, 2], 2, 0, 1, 1, 0, 2)],
                    new(), [1, 0, -1], [3]);
                yield return new([Data([2, 2], .25f, 0, 0, 1), Data([2, 2], 1, 0, 0, -1)],
                    new(new AtenInteger("dim", -2), new AtenNumber("eps", .5)), [.5f, -1], [2], Functional: true);
                break;
            case "_euclidean_dist":
                yield return new([left, right], new(), distances, [3, 2]);
                yield return new([left with { Shape = [1, 3, 2] }, right with { Shape = [1, 2, 2] }],
                    new(), distances, [1, 3, 2]);
                yield return new([Data([1, 2], 4194304, 1), Data([1, 2], 4194304, 2)], new(), [0], [1, 1]);
                break;
            case "cdist" or "_cdist_forward":
                yield return new([left, right], new(p, new AtenInteger("compute_mode", 1)), distances, [3, 2]);
                yield return new([left, right], args, distances, [3, 2]);
                yield return new([left with { Shape = [1, 3, 2] }, right with { Shape = [1, 2, 2] }],
                    new(p, new AtenNone("compute_mode")), distances, [1, 3, 2]);
                if (schema.Name == "cdist")
                {
                    yield return new([left, right], new(), distances, [3, 2]);
                    yield return new([Data([26, 2], [.. Enumerable.Repeat(0f, 52)]), Data([1, 2], 3, 4)],
                        new(), [.. Enumerable.Repeat(5f, 26)], [26, 1]);
                    foreach (int mode in new[] { 0, 1, 2 })
                        yield return new([left, right], new(p, new AtenInteger("compute_mode", mode)),
                            distances, [3, 2], Functional: true);
                }
                break;
            case "_cdist_backward":
                var grad = Data([3, 2], -2, 5, 1, 2, 4, -1);
                yield return new([grad, left, right, Data([3, 2], distances)], new(p), [-3, -4, 1, -2, 1, 4], [3, 2]);
                yield return new([grad, left, right, Data([3, 2], 0, 10, 6, 8, 8, 6)], new(p),
                    [-1.5f, -2, .5f, -1, .5f, 2], [3, 2]);
                break;
            case "pdist" or "_pdist_forward":
                yield return new([left], new(), [3, 4, 5], [3]);
                yield return new([Data([3, 2], 0, 0, 0, 0, 0, 4)], new(p), [0, 4, 4], [3], Functional: schema.Name == "pdist");
                break;
            case "_pdist_backward":
                var seed = Data([3], 1, 2, 5);
                yield return new([seed, left, Data([3], 3, 4, 5)], new(p), [-1, -2, 4, -4, -3, 6], [3, 2]);
                yield return new([seed, Data([3, 2], 0, 0, 0, 0, 0, 4), Data([3], 0, 4, 4)], new(p),
                    [0, -2, 0, -5, 0, 7], [3, 2]);
                break;
            default:
                throw new InvalidDataException("A metric has no oracle.");
        }
    }

    private static FxTensor Data(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
