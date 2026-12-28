using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>First-order derivatives for FP32 layer and RMS normalization.
/// Axes and epsilon follow the bound forward call. Bias is never read by the reverse computation.</summary>
internal static class FxNormalizationGradient
{
    internal static bool Supports(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1 or 2 or 3, Name: "layer_norm" } or
            { Overload: "", Output: 0, Map: null, Slots.Length: 1 or 2, Name: "rms_norm" };

    private static int Trailing(FxAtenCall call, int rank)
    {
        var shape = call.Arguments.Values.SingleOrDefault(a => a.Name == "normalized_shape");
        if (shape is not AtenIntegers { Values.Length: > 0 } axes || axes.Values.Length > rank || rank > 8)
            throw new InvalidDataException("Invalid normalization axes.");
        return axes.Values.Length;
    }

    internal static long Cost(FxAtenCall call, TensorSpec input)
    {
        int trailing = Trailing(call, input.Dimensions.Length);
        int leading = input.Dimensions.Length - trailing;
        bool centered = call.Name == "layer_norm";
        long statistics = sizeof(float);
        for (int i = 0; i < leading; ++i) statistics *= input.Dimensions[i];
        long weightBytes = call.Slots.Length > 1 ? input.Bytes / statistics * sizeof(float) : 0;
        // Includes primal, seed, scale, centered and normalized activations,
        // reduction results, parameters, and a private copy for a raw bias seed.
        return (centered ? 12L : 10L) * input.Bytes + (centered ? 7L : 5L) * statistics
            + (1L + (leading > 0 ? 1 : 0) + (call.Slots.Length == 3 ? 1 : 0)) * weightBytes
            + sizeof(long) * ((centered ? 4L : 2L) * trailing + (call.Slots.Length - 1L) * leading)
            + 2 * sizeof(float);
    }

    internal static (int Input, int? Weight, int? Bias) Create(FxAtenCall call, int seed, int rank,
        Func<FxStep, int> append)
    {
        int trailing = Trailing(call, rank);
        bool centered = call.Name == "layer_norm";
        var epsilon = call.Arguments.Values.SingleOrDefault(a => a.Name == "eps");
        float eps = epsilon is null or AtenNone ? centered ? 1e-5f : 1.1920929e-7f :
            AtenOperations.FloatLiteral(epsilon);
        int first = rank - trailing;
        if (eps <= 0) throw new InvalidDataException("Invalid normalization epsilon.");
        long[] normalized = [.. Enumerable.Range(first, trailing).Select(i => (long)i)];
        long[] batch = [.. Enumerable.Range(0, first).Select(i => (long)i)];
        int x = call.Slots[0];
        bool scaled = call.Slots.Length > 1;
        int centeredInput = centered ? Subtract(x, Mean(x)) : x;
        int variance = Mean(Multiply(centeredInput, centeredInput));
        int denominator = append(new(FxOp.Sqrt, append(new(FxOp.Add, variance, Scalar: eps))));
        int inverse = append(new(FxOp.Reciprocal, denominator));
        int normalizedInput = Multiply(centeredInput, inverse);
        int weighted = scaled ? Multiply(seed, call.Slots[1]) : seed;
        int projected = Multiply(normalizedInput, Mean(Multiply(normalizedInput, weighted)));
        int residual = Subtract(weighted, projected);
        if (centered) residual = Subtract(residual, Mean(weighted));
        return (Multiply(residual, inverse), scaled ? Sum(Multiply(seed, normalizedInput)) : null,
            call.Slots.Length == 3 ? Sum(seed) : null);

        int Multiply(int a, int b) => append(new(FxOp.Multiply, a, b));
        int Subtract(int a, int b) => append(new(FxOp.Subtract, a, b));
        int Mean(int tensor) => append(new(FxOp.Aten, tensor, Call: new("mean", "dim", [tensor],
            new(new AtenIntegers("dim", normalized), new AtenFlag("keepdim", true)))));
        int Sum(int tensor) => first == 0 ? tensor : append(new(FxOp.Aten, tensor,
            Call: new("sum", "dim_IntList", [tensor], new(new AtenIntegers("dim", batch)))));
    }
}
