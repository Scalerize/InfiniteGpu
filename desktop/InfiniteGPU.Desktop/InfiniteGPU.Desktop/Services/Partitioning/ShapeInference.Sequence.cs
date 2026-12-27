using System;
using System.Collections.Generic;
using System.Numerics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    private static TensorLayout Recurrent(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var x = input.Dimensions;
        var weights = call.Input(1).Dimensions;
        var recurrent = call.Input(2).Dimensions;
        if (x.Length != 3 || weights.Length != 3 || recurrent.Length != 3) throw Invalid();
        long directions = Attribute(call.Node, "direction")?.S.ToStringUtf8() switch
        {
            "bidirectional" => 2, null or "forward" or "reverse" => 1, _ => throw Invalid()
        };
        bool batchFirst = Flag(call, "layout", false);
        long frames = x[batchFirst ? 1 : 0], batch = x[batchFirst ? 0 : 1];
        long width = Int(call.Node, "hidden_size", recurrent[2]);
        long gates = call.Node.OpType switch { "LSTM" => 4, "GRU" => 3, _ => 1 };
        if (width <= 0 || weights[0] != directions || recurrent[0] != directions ||
            weights[1] != checked(gates * width) || recurrent[1] != weights[1] || weights[2] != x[2] ||
            recurrent[2] != width) throw Invalid();
        long[] state = batchFirst ? [batch, directions, width] : [directions, batch, width];
        if (call.Has(3) && !call.Input(3).Dimensions.AsSpan().SequenceEqual([directions, checked(2 * gates * width)]) ||
            call.Has(4) && !call.Input(4).Dimensions.AsSpan().SequenceEqual([batch]) ||
            call.Has(5) && !call.Input(5).Dimensions.AsSpan().SequenceEqual(state) ||
            call.Has(6) && !call.Input(6).Dimensions.AsSpan().SequenceEqual(state) ||
            call.Has(7) && !call.Input(7).Dimensions.AsSpan().SequenceEqual([directions, checked(3 * width)])) throw Invalid();
        if (index != 0) return new(input.ElementType, state);
        return new(input.ElementType, batchFirst
            ? [batch, frames, directions, width] : [frames, directions, batch, width]);
    }

    internal static IEnumerable<(OperatorKey, ShapeBinding)> SpectralKernels()
    {
        yield return (new("", "STFT", 17), new(ShortTimeFourier, call =>
        {
            var (length, frames) = SignalGeometry(call);
            return FourierCost(call, length, checked(frames * call.Input(0).Dimensions[0]));
        }));
        yield return (new("", "DFT", 17), new(Fourier, call =>
        {
            var (axis, length, _) = TransformGeometry(call);
            var shape = call.Input(0).Dimensions;
            long transforms = 1;
            for (int i = 0; i < shape.Length - 1; i++)
                if (axis != i) transforms = checked(transforms * shape[i]);
            return FourierCost(call, length, transforms);
        }));
    }

    private static OperatorCost FourierCost(ShapeCall call, long length, long transforms)
    {
        // ORT uses a radix-2 transform or Bluestein convolution. The latter
        // retains the chirp and its spectrum while processing the current row.
        // Include both complex scratch vectors, not only the declared output.
        checked
        {
            if (length is <= 0 or > int.MaxValue) throw Invalid();
            bool radix = BitOperations.IsPow2(length);
            long capacity = radix ? length : (long)BitOperations.RoundUpToPowerOf2((ulong)(2 * length - 1));
            long width = call.Input(0).ElementType == 11 ? 8 : 4;
            long workspace = capacity * (radix ? 2 : 6) * 2 * width;
            double work = (double)transforms * (radix ? 1 : 3) * capacity * Math.Max(1, Math.Log2(capacity)) * 5;
            return new(workspace, work);
        }
    }

    private static TensorLayout ShortTimeFourier(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        var (length, frames) = SignalGeometry(call);
        return new(input.ElementType, [input.Dimensions[0], frames,
            Flag(call, "onesided", true) ? length / 2 + 1 : length, 2]);
    }

    private static (long Length, long Frames) SignalGeometry(in ShapeCall call)
    {
        var input = call.Input(0);
        var signal = input.Dimensions;
        bool oneSided = Flag(call, "onesided", true);
        if (signal.Length is not (2 or 3) ||
            signal.Length == 3 && (signal[2] is not (1 or 2) || signal[2] == 2 && oneSided)) throw Invalid();
        // A complex signal must be explicitly framed and windowed. It cannot
        // be treated as a contiguous array of real-valued samples.
        if (signal.Length == 3 && signal[2] == 2) throw Unknown(call.Node);
        long step = SignalScalar(call, 1, 0);
        long? window = call.Has(2) ? call.Input(2).Dimensions is [long w] ? w : throw Invalid() : null;
        long length = SignalScalar(call, 3, window ?? signal[1]);
        if (step < 1 || length < 1 || window != null && window != length || signal[1] < length) throw Invalid();
        long frames = checked((signal[1] - length) / step + 1);
        // The native STFT sizes frame buffers from an FP32 quotient.
        if (frames != checked((long)MathF.Floor((signal[1] - length) / (float)step) + 1)) throw Unknown(call.Node);
        return (length, frames);
    }

    private static TensorLayout Fourier(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var input = call.Input(0);
        long[] result = (long[])input.Dimensions.Clone();
        var (axis, length, real) = TransformGeometry(call);
        result[axis] = Flag(call, "onesided", false) && !real ? length / 2 + 1 : length;
        result[^1] = real ? 1 : 2;
        return new(input.ElementType, result);
    }

    private static (int Axis, long Length, bool Real) TransformGeometry(in ShapeCall call)
    {
        var result = call.Input(0).Dimensions;
        bool oneSided = Flag(call, "onesided", false);
        bool inverse = Flag(call, "inverse", false);
        if (result.Length < 2 || result[^1] is not (1 or 2) || oneSided && result[^1] != (inverse ? 2 : 1))
            throw Invalid();
        long raw = call.Key.Version >= 20 ? SignalScalar(call, 2, -2) : Int(call.Node, "axis", 1);
        int axis = Axis(raw, result.Length);
        if (axis + 1 == result.Length) throw Invalid();
        long length = SignalScalar(call, 1, oneSided && inverse ? checked(2 * (result[axis] - 1)) : result[axis]);
        if (length <= 0 || result[axis] <= 0) throw Invalid();
        // Truncation must have been made explicit by the portable lowering.
        if (length < result[axis] && !(oneSided && inverse)) throw Unknown(call.Node);
        return (axis, length, oneSided && inverse);
    }

    private static long SignalScalar(in ShapeCall call, int input, long fallback) =>
        !call.Has(input) ? fallback : call.Input(input).Integers is [long value] ? value : throw Unknown(call.Node);

    private static bool Flag(in ShapeCall call, string key, bool fallback) =>
        Int(call.Node, key, fallback ? 1 : 0) switch { 0 => false, 1 => true, _ => throw Invalid() };
}
