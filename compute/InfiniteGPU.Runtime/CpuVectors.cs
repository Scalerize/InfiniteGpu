using CommunityToolkit.HighPerformance;
using InfiniteGPU.Compute.Operators;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace InfiniteGPU.Runtime;

/// <summary>Dense FP32 operations with direct contiguous loads and stores. The BCL chooses
/// the vector width for the current process, including scalar tails and non-SIMD systems.</summary>
internal static class CpuVectors
{
    internal static bool Supports(TensorRegion program, int index)
    {
        var step = program.Steps[index];
        if (step.Operation is not TensorOperation { Kind: OperationKind.Abs or OperationKind.Neg or
            OperationKind.Ceil or OperationKind.Floor or OperationKind.Round or OperationKind.Trunc or
            OperationKind.Sqrt or OperationKind.Reciprocal or OperationKind.Identity or
            OperationKind.Acos or OperationKind.Acosh or OperationKind.Asin or OperationKind.Asinh or
            OperationKind.Atan or OperationKind.Atanh or OperationKind.Cos or OperationKind.Cosh or
            OperationKind.Exp or OperationKind.Log or OperationKind.Log2 or OperationKind.Log10 or
            OperationKind.Sin or OperationKind.Sinh or OperationKind.Tan or OperationKind.Tanh or
            OperationKind.Sigmoid or OperationKind.Rsqrt or OperationKind.Relu or
            OperationKind.Add or OperationKind.Sub or OperationKind.Mul or OperationKind.Div or
            OperationKind.FMin or OperationKind.FMax or OperationKind.Hypot or OperationKind.AddRelu or
            OperationKind.Frac or OperationKind.Deg2Rad or OperationKind.Rad2Deg or
            OperationKind.Log1P or OperationKind.ExpM1 or OperationKind.LogSigmoidBuffer or
            OperationKind.Pow }) return false;
        var output = program.Values[program.InputCount + index];
        if (output.Type is ScalarType.Int32 or ScalarType.Int64 or ScalarType.UInt64)
            return CpuIntegerVectors.Supports(program, step, output);
        if (output.Type != ScalarType.Float32 || output.VariableAxis.HasValue) return false;
        foreach (int id in step.Inputs)
            if (program.Values[id].Type != ScalarType.Float32 || program.Values[id].VariableAxis.HasValue) return false;
        // RegionShapes has already validated each pair of broadcast dimensions.
        return step.Inputs.Length == 2 || step.Inputs.Length == 1 && output.Matches(program.Values[step.Inputs[0]]);
    }

    internal static void Run(OperationKind kind, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b,
        Span<byte> result, CancellationToken token)
    {
        var left = a.Cast<byte, float>();
        var right = b.Cast<byte, float>();
        var destination = result.Cast<byte, float>();
        bool scalarLeft = left.Length == 1 && destination.Length > 1;
        bool scalarRight = right.Length == 1 && destination.Length > 1;
        // Allow prompt cancellation of long transfers while amortizing the dispatch over a contiguous block.
        const int block = 16384;
        for (int i = 0; i < destination.Length;)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(block, destination.Length - i);
            var z = destination.Slice(i, length);
            if (scalarLeft || scalarRight)
            {
                if (scalarLeft) Broadcast(kind, right.Slice(i, length), left[0], true, z);
                else Broadcast(kind, left.Slice(i, length), right[0], false, z);
                i += length;
                continue;
            }
            var x = left.Slice(i, length);
            var y = right.IsEmpty ? default : right.Slice(i, length);
            switch (kind)
            {
                case OperationKind.Identity: x.CopyTo(z); break;
                case OperationKind.Abs: TensorPrimitives.Abs(x, z); break;
                case OperationKind.Neg: TensorPrimitives.Negate(x, z); break;
                case OperationKind.Ceil: TensorPrimitives.Ceiling(x, z); break;
                case OperationKind.Floor: TensorPrimitives.Floor(x, z); break;
                case OperationKind.Round: TensorPrimitives.Round(x, z); break;
                case OperationKind.Trunc: TensorPrimitives.Truncate(x, z); break;
                case OperationKind.Sqrt: TensorPrimitives.Sqrt(x, z); break;
                case OperationKind.Reciprocal: TensorPrimitives.Reciprocal(x, z); break;
                case OperationKind.Acos: TensorPrimitives.Acos(x, z); break;
                case OperationKind.Acosh: TensorPrimitives.Acosh(x, z); break;
                case OperationKind.Asin: TensorPrimitives.Asin(x, z); break;
                case OperationKind.Asinh: TensorPrimitives.Asinh(x, z); break;
                case OperationKind.Atan: TensorPrimitives.Atan(x, z); break;
                case OperationKind.Atanh: TensorPrimitives.Atanh(x, z); break;
                case OperationKind.Cos: TensorPrimitives.Cos(x, z); break;
                case OperationKind.Cosh: TensorPrimitives.Cosh(x, z); break;
                case OperationKind.Exp: TensorPrimitives.Exp(x, z); break;
                case OperationKind.Log: TensorPrimitives.Log(x, z); break;
                case OperationKind.Log2: TensorPrimitives.Log2(x, z); break;
                case OperationKind.Log10: TensorPrimitives.Log10(x, z); break;
                case OperationKind.Sin: TensorPrimitives.Sin(x, z); break;
                case OperationKind.Sinh: CpuStableMath.Hyperbolic(x, z, tangent: false); break;
                // The 128-bit tangent reduction in .NET 11 loses precision near an odd multiple
                // of pi/2. Keep the scalar reference on narrow targets, including the block tail.
                case OperationKind.Tan when !System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated:
                    for (int j = 0; j < length; j++) z[j] = MathF.Tan(x[j]);
                    break;
                case OperationKind.Tan: TensorPrimitives.Tan(x, z); break;
                case OperationKind.Tanh: CpuStableMath.Hyperbolic(x, z, tangent: true); break;
                case OperationKind.Sigmoid: TensorPrimitives.Sigmoid(x, z); break;
                case OperationKind.Rsqrt: TensorPrimitives.ReciprocalSqrt(x, z); break;
                case OperationKind.Relu: TensorPrimitives.Max(x, 0f, z); break;
                case OperationKind.Frac: Fraction(x, z); break;
                case OperationKind.Deg2Rad: TensorPrimitives.Multiply(x, (float)(Math.PI / 180), z); break;
                case OperationKind.Rad2Deg: TensorPrimitives.Multiply(x, (float)(180 / Math.PI), z); break;
                case OperationKind.Log1P: CpuStableMath.Run(x, z, logarithm: true); break;
                case OperationKind.ExpM1: CpuStableMath.Run(x, z, logarithm: false); break;
                case OperationKind.LogSigmoidBuffer:
                    TensorPrimitives.Abs(x, z);
                    TensorPrimitives.Negate(z, z);
                    TensorPrimitives.Exp(z, z);
                    break;
                case OperationKind.FMin: TensorPrimitives.MinNumber(x, y, z); break;
                case OperationKind.FMax: TensorPrimitives.MaxNumber(x, y, z); break;
                case OperationKind.Hypot: TensorPrimitives.Hypot(x, y, z); break;
                case OperationKind.AddRelu:
                    TensorPrimitives.Add(x, y, z);
                    TensorPrimitives.Clamp(z, 0f, float.MaxValue, z);
                    break;
                case OperationKind.Pow: TensorPrimitives.Pow(x, y, z); break;
                case OperationKind.Add: TensorPrimitives.Add(x, y, z); break;
                case OperationKind.Sub: TensorPrimitives.Subtract(x, y, z); break;
                case OperationKind.Mul: TensorPrimitives.Multiply(x, y, z); break;
                case OperationKind.Div: TensorPrimitives.Divide(x, y, z); break;
                default: throw new InvalidDataException("Invalid contiguous arithmetic kernel.");
            }
            i += length;
        }
    }

    // Subtract before storing so the result can alias a dead intermediate.
    private static void Fraction(ReadOnlySpan<float> input, Span<float> output)
    {
        ref float source = ref MemoryMarshal.GetReference(input);
        ref float destination = ref MemoryMarshal.GetReference(output);
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
            for (; i <= input.Length - Vector512<float>.Count; i += Vector512<float>.Count)
            {
                var x = Vector512.LoadUnsafe(ref source, (nuint)i);
                (x - Vector512.Truncate(x)).StoreUnsafe(ref destination, (nuint)i);
            }
        if (Vector256.IsHardwareAccelerated)
            for (; i <= input.Length - Vector256<float>.Count; i += Vector256<float>.Count)
            {
                var x = Vector256.LoadUnsafe(ref source, (nuint)i);
                (x - Vector256.Truncate(x)).StoreUnsafe(ref destination, (nuint)i);
            }
        if (Vector128.IsHardwareAccelerated)
            for (; i <= input.Length - Vector128<float>.Count; i += Vector128<float>.Count)
            {
                var x = Vector128.LoadUnsafe(ref source, (nuint)i);
                (x - Vector128.Truncate(x)).StoreUnsafe(ref destination, (nuint)i);
            }
        for (; i < input.Length; ++i) output[i] = input[i] - MathF.Truncate(input[i]);
    }

    private static void Broadcast(OperationKind kind, ReadOnlySpan<float> values, float scalar, bool first,
        Span<float> destination)
    {
        switch (kind)
        {
            case OperationKind.Add: TensorPrimitives.Add(values, scalar, destination); break;
            case OperationKind.Mul: TensorPrimitives.Multiply(values, scalar, destination); break;
            case OperationKind.Sub when first: TensorPrimitives.Subtract(scalar, values, destination); break;
            case OperationKind.Sub: TensorPrimitives.Subtract(values, scalar, destination); break;
            case OperationKind.Div when first: TensorPrimitives.Divide(scalar, values, destination); break;
            case OperationKind.Div: TensorPrimitives.Divide(values, scalar, destination); break;
            case OperationKind.FMin: TensorPrimitives.MinNumber(values, scalar, destination); break;
            case OperationKind.FMax: TensorPrimitives.MaxNumber(values, scalar, destination); break;
            case OperationKind.Hypot:
                for (int i = 0; i < values.Length; ++i) destination[i] = float.Hypot(values[i], scalar);
                break;
            case OperationKind.AddRelu:
                TensorPrimitives.Add(values, scalar, destination);
                TensorPrimitives.Clamp(destination, 0f, float.MaxValue, destination);
                break;
            case OperationKind.Pow when first: TensorPrimitives.Pow(scalar, values, destination); break;
            case OperationKind.Pow: TensorPrimitives.Pow(values, scalar, destination); break;
            default: throw new InvalidDataException("Invalid scalar broadcast.");
        }
    }
}
