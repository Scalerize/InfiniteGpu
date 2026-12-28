using System.Numerics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal sealed class FourierLayout
{
    internal int[] Shape { get; }
    internal int Length { get; }
    internal int MaxLine { get; }
    internal int Convolution { get; }
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }
    internal double Divisor { get; }

    internal FourierLayout(FourierTransform op, TensorSpec input)
    {
        if (input.Type is not (ScalarType.Float32 or ScalarType.Complex64) ||
            op.Spectrum == Spectrum.Half && input.Type != ScalarType.Float32) throw Invalid();
        var dims = input.Dimensions.ToArray();
        long volume = 1;
        for (int i = 0; i < op.Axes.Length; ++i)
        {
            int axis = op.Axes[i], n = op.Lengths[i];
            if (axis >= dims.Length || op.Spectrum == Spectrum.Shift && n != dims[axis] ||
                n > int.MaxValue / volume) throw Invalid();
            dims[axis] = n;
            volume *= n;
            MaxLine = Math.Max(MaxLine, n);
            if (!BitOperations.IsPow2(n) && op.Spectrum != Spectrum.Shift)
            {
                if (n > (1 << 25)) throw Invalid();
                Convolution = Math.Max(Convolution, (int)BitOperations.RoundUpToPowerOf2(2u * (uint)n - 1));
            }
        }
        Divisor = op.Scale switch { FourierScale.ByLength => volume, FourierScale.Orthogonal => Math.Sqrt(volume), _ => 1 };
        Shape = Array.ConvertAll(dims, n => (int)n);
        long elements = 1;
        foreach (long n in dims)
        {
            if (n > int.MaxValue / elements) throw Invalid();
            elements *= n;
        }
        Length = (int)elements;
        if (op.Spectrum == Spectrum.Half) dims[op.Axes[^1]] = 1 + op.Lengths[^1] / 2;
        Output = new(op.Spectrum switch
        {
            Spectrum.Real => ScalarType.Float32,
            Spectrum.Shift => input.Type,
            _ => ScalarType.Complex64
        }, dims);
        Workspace = (elements + MaxLine + 2L * Convolution) * 2 * sizeof(double);
        if (Workspace > int.MaxValue) throw Invalid();
        foreach (int n in op.Lengths)
        {
            long cost = op.Spectrum == Spectrum.Shift ? 1 :
                BitOperations.IsPow2(n) ? 1 + 5 * BitOperations.Log2((uint)n) :
                16L * Convolution * (1 + BitOperations.Log2((uint)Convolution)) / n;
            Work += cost * elements;
        }
    }

    private static InvalidDataException Invalid() => new("Invalid or oversized Fourier transform.");
}
