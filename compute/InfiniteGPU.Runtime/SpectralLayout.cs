using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Resolve the packed real/imaginary layout to the shared complex transform geometry.</summary>
internal sealed class SpectralLayout
{
    internal TensorSpec Output { get; }
    internal long Work { get; }
    internal long Workspace { get; }

    internal SpectralLayout(SpectralTransform op, TensorSpec[] inputs)
    {
        var signal = inputs[0].Dimensions.AsSpan();
        bool framed = op.Kind == OperationKind.STFT;
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.Type != ScalarType.Float32) ||
            (framed ? signal.Length is not (2 or 3) : op.Axis >= signal.Length - 1)) throw Invalid();
        long components = framed && signal.Length == 2 ? 1 : signal[^1];
        if (components is not (1 or 2) || op.OneSided && components != (op.Inverse ? 2 : 1)) throw Invalid();
        bool real = op.OneSided && op.Inverse;
        long sourceLength = signal[op.Axis];
        long length = op.Length ?? (real ? (sourceLength - 1) * 2 : sourceLength);
        long frames = 0;
        if (framed)
        {
            if (op.Window)
            {
                if (inputs[1].Dimensions.AsSpan() is not [long window] ||
                    op.Length.HasValue && length != window) throw Invalid();
                length = window;
            }
            if (sourceLength < length) throw Invalid();
            frames = (sourceLength - length) / op.Step + 1;
            // Native STFT computes this quotient in single precision.
            if (frames != (long)MathF.Floor((sourceLength - length) / (float)op.Step) + 1) throw Invalid();
        }
        if (length is < 1 or > int.MaxValue) throw Invalid();

        var transform = new FourierTransform(real ? Spectrum.Real : op.OneSided ? Spectrum.Half : Spectrum.Full,
            op.Inverse ? FourierScale.ByLength : FourierScale.None, op.Inverse,
            [framed ? 2 : op.Axis], [(int)length]);
        var logical = new TensorSpec(components == 2 ? ScalarType.Complex64 : ScalarType.Float32,
            framed ? [signal[0], frames, length] : signal[..^1]);
        var fft = new FourierLayout(transform, logical);
        Output = new(ScalarType.Float32, [.. fft.Output.Dimensions, real ? 1 : 2]);

        // Charge both routes before choosing a target. Framing uses Gather plus a window product.
        // Inverse real transforms additionally materialize paired bins and an explicit mask.
        checked
        {
            long expanded = (long)fft.Length * 2 * sizeof(double);
            long source = inputs.Sum(x => (long)x.Bytes);
            long temporaries = fft.Workspace + 4L * fft.Convolution * 2 * sizeof(double) + 2 * source;
            if (framed)
                temporaries += 2 * expanded + (frames * length + frames + length) * sizeof(long);
            else if (real || op.Length != null)
                temporaries += (real ? 3 : 1) * expanded + (8 * signal.Length + (real ? 7 * length : 0)) * sizeof(long);
            Workspace = temporaries + 4 * sizeof(long);
            Work = fft.Work + source / sizeof(float) + fft.Length * (real ? 6L : op.Window ? 4L : 2L);
        }
    }

    private static InvalidDataException Invalid() => new("Invalid packed Fourier signal or frame geometry.");
}
