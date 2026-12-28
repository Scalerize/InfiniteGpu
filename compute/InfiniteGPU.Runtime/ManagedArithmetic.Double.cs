using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    internal static TensorSpec DoubleShape(DoubleArithmetic operation, TensorSpec[] inputs)
    {
        if (!operation.Accepts(inputs.Length) ||
            inputs.Any(x => x.IsAffineQuantized || x.Dimensions.Length > 8 ||
                x.Type is not (ScalarType.Float64 or ScalarType.Float32 or ScalarType.Int64 or ScalarType.Int32)) ||
            operation.Function == DoubleFunction.Convert && inputs[0].Type == ScalarType.Float64 ||
            operation.Function == DoubleFunction.Copy && inputs[0].Type != ScalarType.Float64)
            throw Incompatible();
        var shape = inputs[0].Dimensions.AsSpan();
        if (inputs.Length == 2)
            shape = TensorDimensions.Broadcast(shape, inputs[1].Dimensions.AsSpan()) ?? throw Incompatible();
        return new(ScalarType.Float64, shape);
    }

    private static void RealPower(DoubleArithmetic op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> result, CancellationToken token)
    {
        if (!DoubleShape(op, inputs).Matches(output)) throw Incompatible();
        var values = MemoryMarshal.Cast<byte, double>(result);
        int i = 0;
        var left = data[0].Span;
        var right = data.Length == 2 ? data[1].Span : default;
        if (op.Function == DoubleFunction.Copy)
        {
            left.CopyTo(result);
            token.ThrowIfCancellationRequested();
            return;
        }
        // Conversion is exact for every binary32 value. Vector.Widen honors
        // the hardware vector width and preserves signed zero in the tail.
        if (Vector.IsHardwareAccelerated && op.Function == DoubleFunction.Convert && inputs[0].Type == ScalarType.Float32)
        {
            var x = MemoryMarshal.Cast<byte, float>(left);
            for (; i <= x.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                Vector.Widen(new Vector<float>(x[i..]), out var low, out var high);
                low.CopyTo(values[i..]);
                high.CopyTo(values[(i + Vector<double>.Count)..]);
            }
        }
        // Preserve Math.Pow for general exponents, NaNs, signed zero, poles
        // and negative bases. Squaring has a direct vector implementation.
        if (Vector.IsHardwareAccelerated && op.Function == DoubleFunction.Exponent &&
            op.Literal == 2d && inputs[0].Type == ScalarType.Float64)
        {
            var x = MemoryMarshal.Cast<byte, double>(left);
            for (; i <= x.Length - Vector<double>.Count; i += Vector<double>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var lane = new Vector<double>(x[i..]);
                (lane * lane).CopyTo(values[i..]);
            }
        }
        bool flatLeft = inputs[0].Dimensions.AsSpan().SequenceEqual(output.Dimensions.AsSpan());
        bool flatRight = inputs.Length == 2 && inputs[1].Dimensions.AsSpan().SequenceEqual(output.Dimensions.AsSpan());
        for (; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            double a = Read(left, inputs[0].Type, flatLeft ? i : Offset(i, inputs[0], output));
            values[i] = op.Function switch
            {
                DoubleFunction.Convert => a,
                DoubleFunction.Base => Math.Pow(op.Literal, a),
                DoubleFunction.Exponent when op.Literal == 2d => a * a,
                DoubleFunction.Exponent => Math.Pow(a, op.Literal),
                _ => Math.Pow(a, Read(right, inputs[1].Type, flatRight ? i : Offset(i, inputs[1], output)))
            };
        }

        static double Read(ReadOnlySpan<byte> data, ScalarType type, int pos) => type switch
        {
            ScalarType.Float32 => MemoryMarshal.Cast<byte, float>(data)[pos],
            ScalarType.Float64 => MemoryMarshal.Cast<byte, double>(data)[pos],
            ScalarType.Int32 => MemoryMarshal.Cast<byte, int>(data)[pos],
            ScalarType.Int64 => MemoryMarshal.Cast<byte, long>(data)[pos],
            _ => throw Incompatible()
        };
    }
}
