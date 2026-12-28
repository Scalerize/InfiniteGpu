using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Short Fourier projections with closed reference values, independent of the FFT implementation.</summary>
internal readonly record struct SpectralProbe(bool Complex, bool Inverse, bool Half, bool Window)
{
    internal static SpectralProbe Of(SpectralTransform spectrum, TensorSpec input) =>
        new(input.Dimensions[^1] == 2 && (input.Dimensions.Length > 2 || spectrum.Kind == OperationKind.DFT),
            spectrum.Inverse, spectrum.OneSided, spectrum.Window);

    internal static IEnumerable<SpectralProbe> Cases(OperationKind kind)
    {
        if (kind == OperationKind.STFT)
        {
            foreach (bool window in new[] { true, false })
            {
                yield return new(false, false, true, window);
                yield return new(false, false, false, window);
                yield return new(true, false, false, window);
            }
            yield break;
        }
        foreach (bool inverse in new[] { false, true })
        {
            yield return new(false, inverse, false, false);
            yield return new(true, inverse, false, false);
            yield return new(inverse, inverse, true, false);
        }
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        bool frames = kind == OperationKind.STFT;
        var signal = new TensorSpec(ScalarType.Float32, [side, frames ? 12 : Inverse && Half ? 5 : 8, Complex ? 2 : 1]);
        var operation = frames
            ? SpectralTransform.Framed(4, Window ? null : 8, Window, Half)
            : SpectralTransform.Discrete(1, inverse: Inverse, oneSided: Half);
        return Window
            ? new([signal, new(ScalarType.Float32, [8])], [new(operation, [0, 1])], [2], 1 << 20)
            : new([signal], [new(operation, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (SpectralTransform)program.Steps[0].Operation;
        var dims = program.Values[0].Dimensions;
        byte[][] data = program.Values.Take(program.InputCount).Select(v => new byte[v.Bytes]).ToArray();
        var input = MemoryMarshal.Cast<byte, float>(data[0]);
        for (int i = 0; i < input.Length; ++i) input[i] = (((i * 13 + seed) & 31) - 15) / 32f;
        Span<float> window = op.Window ? MemoryMarshal.Cast<byte, float>(data[1]) : [];
        for (int i = 0; i < window.Length; ++i) window[i] = (i + 1) / 8f;

        var expected = new byte[program.Values[^1].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(expected);
        bool real = op.OneSided && op.Inverse;
        int offset = 0;
        for (int b = 0; b < dims[0]; ++b)
        for (int frame = 0; frame < (op.Kind == OperationKind.STFT ? 2 : 1); ++frame)
        for (int k = 0; k < (op.OneSided && !real ? 5 : 8); ++k)
        {
            double re = 0, im = 0;
            for (int t = 0; t < 8; ++t)
            {
                int sample = real && t > 4 ? 8 - t : t;
                int index = (b * (int)dims[1] + frame * op.Step + sample) * (int)dims[2];
                double x = input[index], y = dims[2] == 2 ? input[index + 1] : 0;
                if (real && t > 4) y = -y;
                var (sin, cos) = Math.SinCos((op.Inverse ? Math.Tau : -Math.Tau) * t * k / 8);
                double scale = op.Inverse ? .125 : op.Window ? window[t] : 1;
                re += (x * cos - y * sin) * scale;
                im += (x * sin + y * cos) * scale;
            }
            output[offset++] = (float)re;
            if (!real) output[offset++] = (float)im;
        }
        return (data, expected);
    }
}
