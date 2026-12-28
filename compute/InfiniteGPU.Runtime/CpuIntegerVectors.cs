using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using CommunityToolkit.HighPerformance;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Contiguous signed operations use native-width SIMD, including two's-complement
/// wraparound. Scalar broadcasts and mixed shapes stay on the native graph path.</summary>
internal static class CpuIntegerVectors
{
    internal static bool Supports(TensorRegion program, RegionStep step, TensorSpec output)
    {
        if (output.VariableAxis.HasValue || step.Operation is not TensorOperation
            { Kind: OperationKind.Identity or OperationKind.Add or OperationKind.Sub or OperationKind.Mul }) return false;
        foreach (int id in step.Inputs)
            if (!output.Matches(program.Values[id])) return false;
        return true;
    }

    internal static void Run<T>(OperationKind kind, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second,
        Span<byte> result, CancellationToken token) where T : unmanaged, IBinaryInteger<T>
    {
        var left = first.Cast<byte, T>();
        var right = second.Cast<byte, T>();
        var destination = result.Cast<byte, T>();
        int block = 64 * 1024 / Unsafe.SizeOf<T>();
        for (int i = 0; i < destination.Length;)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(block, destination.Length - i);
            var x = left.Slice(i, length);
            var buffer = destination.Slice(i, length);
            switch (kind)
            {
                case OperationKind.Identity: x.CopyTo(buffer); break;
                case OperationKind.Add: TensorPrimitives.Add(x, right.Slice(i, length), buffer); break;
                case OperationKind.Sub: TensorPrimitives.Subtract(x, right.Slice(i, length), buffer); break;
                case OperationKind.Mul: TensorPrimitives.Multiply(x, right.Slice(i, length), buffer); break;
                default: throw new NotSupportedException("Unsupported integer instruction.");
            }
            i += length;
        }
    }
}
