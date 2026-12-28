using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static TensorLiteral FrequencyBins(bool real, AtenArguments args, ScalarType? type)
    {
        long n = args.Integer("n");
        double d = args.Number("d", 1);
        long size = real ? n / 2 + 1 : n;
        if (type is not (null or ScalarType.Float32) || n < 1 || size is < 1 or > TensorLiteral.MaximumElements ||
            d == 0 || !float.IsFinite((float)(1 / (d * n)))) throw Unsupported();
        var bins = new float[(int)size];
        for (int i = 0; i < bins.Length; ++i)
        {
            long frequency = real || i < (n + 1) / 2 ? i : i - n;
            bins[i] = (float)(frequency / (d * n));
            if (!float.IsFinite(bins[i])) throw Unsupported();
        }
        return TensorLiteral.Floats([size], bins);
    }

    private static AtenBinding BindFramed(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        bool inverse = schema.Name == "istft";
        bool center = (inverse || schema.Overload == "center") && args.Get("center") is not AtenFlag { Value: false };
        if (inputs.Count is not (1 or 2) ||
            args.Get("align_to_window") is not (null or AtenNone) ||
            args.Get("pad_mode") is not (null or AtenText { Value: "reflect" }) ||
            inverse && args.Flag("return_complex") ||
            !inverse && args.Get("return_complex") is not AtenFlag { Value: true })
            throw Unsupported();
        int length = Positive(args.Integer("n_fft"));
        int hop = Positive(args.Integer("hop_length", length / 4));
        int width = Positive(args.Integer("win_length", length));
        bool half = args.Get("onesided") is AtenFlag flag ? flag.Value :
            !inverse || inputs[0].Dimensions.Length >= 2 && inputs[0].Dimensions[^2] != length;
        var transform = new WindowedFourier(length, hop, width, inputs.Count == 2, inverse, center,
            args.Flag("normalized"), half, args.Get("length") is AtenInteger size ? Positive(size.Value) : null);
        return new(transform, inputs.Count == 2 ? [0, 1] : [0], [], RegionShapes.Infer(transform, [.. inputs]));

        static int Positive(long value) => value is > 0 and <= int.MaxValue ? (int)value : throw Invalid();
    }

    private static AtenBinding BindFourier(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        if (schema.Name is "stft" or "istft") return BindFramed(schema, inputs, args);
        if (inputs.Count != 1) throw Invalid();
        var input = inputs[0];
        int rank = input.Dimensions.Length;
        string name = schema.Name;
        bool lowLevel = name.StartsWith('_');
        bool shift = name is "fft_fftshift" or "fft_ifftshift";
        bool inverse = name == "_fft_c2c" ? !args.Flag("forward") :
            name == "_fft_c2r" || name.StartsWith("fft_i", StringComparison.Ordinal);
        bool two = name.EndsWith('2') && !lowLevel;
        bool multi = name.EndsWith('n') || two || lowLevel || shift;
        var spectrum = name switch
        {
            "fft_fftshift" or "fft_ifftshift" => Spectrum.Shift,
            "_fft_r2c" => args.Flag("onesided") ? Spectrum.Half : Spectrum.Full,
            "fft_rfft" or "fft_rfft2" or "fft_rfftn" or "fft_ihfft" or "fft_ihfft2" or "fft_ihfftn" => Spectrum.Half,
            "fft_irfft" or "fft_irfft2" or "fft_irfftn" or "fft_hfft" or "fft_hfft2" or "fft_hfftn" or "_fft_c2r" => Spectrum.Real,
            _ => Spectrum.Full
        };
        if (lowLevel && input.Type != (name == "_fft_r2c" ? ScalarType.Float32 : ScalarType.Complex64))
            throw Invalid();
        long[] dims = args.Axes("dim");
        long[] lengths = args.Axes(multi ? "s" : "n");
        if (dims.Length == 0)
        {
            if (lowLevel || args.Get("dim") is AtenIntegers) throw Unsupported();
            int count = two ? 2 : !multi ? 1 : lengths.Length == 0 ? rank : lengths.Length;
            if (count < 1 || count > rank) throw Invalid();
            dims = [.. Enumerable.Range(rank - count, count).Select(i => (long)i)];
        }
        if (lengths.Length != 0 && lengths.Length != dims.Length || two && dims.Length != 2) throw Invalid();
        int[] axes = new int[dims.Length], sizes = new int[dims.Length];
        for (int i = 0; i < dims.Length; ++i)
        {
            long axis = dims[i] < 0 ? rank + dims[i] : dims[i];
            if (axis < 0 || axis >= rank) throw Invalid();
            axes[i] = (int)axis;
            long length = lengths.Length == 0 ? -1 : lengths[i];
            if (length == -1)
            {
                length = input.Dimensions[axes[i]];
                if (spectrum == Spectrum.Real && i == dims.Length - 1)
                    length = args.Integer("last_dim_size", 2 * (length - 1));
            }
            if (length is < 1 or > int.MaxValue) throw Invalid();
            sizes[i] = (int)length;
        }
        var scale = lowLevel ? args.Integer("normalization") switch
        {
            0 => FourierScale.None,
            1 => FourierScale.Orthogonal,
            2 => FourierScale.ByLength,
            _ => throw Invalid()
        } : args.Get("norm") switch
        {
            null or AtenNone or AtenText { Value: "backward" } => inverse && !shift ? FourierScale.ByLength : FourierScale.None,
            AtenText { Value: "forward" } => inverse ? FourierScale.None : FourierScale.ByLength,
            AtenText { Value: "ortho" } => FourierScale.Orthogonal,
            _ => throw Invalid()
        };
        var op = new FourierTransform(spectrum, scale, inverse, axes, sizes);
        return new(op, [0], [], RegionShapes.Infer(op, [input]));
    }
}
