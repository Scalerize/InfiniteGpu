using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal sealed class WindowedLayout
{
    internal int Batch { get; }
    internal int Bins { get; }
    internal int Frames { get; }
    internal int Trim { get; }
    internal int Samples { get; }
    internal int Covered { get; }
    internal FourierLayout Line { get; }
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal WindowedLayout(WindowedFourier op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.VariableAxis != null) ||
            op.Window && (inputs[1].Type != ScalarType.Float32 ||
            inputs[1].Dimensions is not [var window] || window != op.Width)) throw Invalid();
        var input = inputs[0];
        var shape = input.Dimensions.AsSpan();
        int rank = op.Inverse ? 2 : 1;
        if (shape.Length != rank && shape.Length != rank + 1) throw Invalid();
        bool batched = shape.Length > rank;
        Batch = batched ? (int)shape[0] : 1;
        Bins = op.OneSided ? 1 + op.Length / 2 : op.Length;
        Trim = op.Center ? op.Length / 2 : 0;
        var fft = new FourierTransform(op.Inverse ? Spectrum.Real : op.OneSided ? Spectrum.Half : Spectrum.Full,
            op.Normalized ? FourierScale.Orthogonal : op.Inverse ? FourierScale.ByLength : FourierScale.None,
            op.Inverse, [0], [op.Length]);
        Line = new FourierLayout(fft, new(op.Inverse ? ScalarType.Complex64 : ScalarType.Float32, [op.Length]));
        if (op.Inverse)
        {
            if (input.Type != ScalarType.Complex64 || shape[^2] != Bins) throw Invalid();
            Frames = (int)shape[^1];
            long span = op.Length + (long)op.Hop * (Frames - 1);
            long count = op.OutputLength ?? (span - 2L * Trim);
            if (span > int.MaxValue || count is < 1 or > int.MaxValue || op.Center && Trim == 0 && !op.OutputLength.HasValue)
                throw Invalid();
            Samples = (int)count;
            Covered = (int)Math.Min(count, span - Trim);
            Output = new(ScalarType.Float32, batched ? [Batch, Samples] : [Samples]);
        }
        else
        {
            if (input.Type != ScalarType.Float32 || shape[^1] <= Trim) throw Invalid();
            Samples = (int)shape[^1];
            long padded = Samples + 2L * Trim;
            if (padded < op.Length || padded > int.MaxValue) throw Invalid();
            Frames = (int)((padded - op.Length) / op.Hop + 1);
            Output = new(ScalarType.Complex64, batched ? [Batch, Bins, Frames] : [Bins, Frames]);
        }

        // Reuse a single transform and Bluestein workspace for all frames and channels.
        // Overlap weights depend on the window only and are common to every channel.
        Workspace = (op.Length + 2L * Line.Convolution) * 2 * sizeof(double) + (long)Covered * sizeof(float);
        if (Workspace > int.MaxValue) throw Invalid();
        Work = checked((long)Batch * Frames * (Line.Work + op.Length * (op.Inverse ? 5L : 2L)) +
            (long)Batch * Covered);
    }

    private static InvalidDataException Invalid() => new("Invalid or oversized windowed Fourier signal.");
}
