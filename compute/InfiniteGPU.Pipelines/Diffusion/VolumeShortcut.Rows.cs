using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal static partial class VolumeShortcut
{
    // Walk the destination in storage order, with no strided tensor iterator or
    // extra raster. The source and destination may independently be NCTHW or NTCHW.
    private static bool TryRows(Tensor target, Tensor source, int time, CancellationToken ct)
    {
        if (!Dense(source, out var input, out bool sourceTimeFirst) ||
            !Dense(target, out var output, out bool targetTimeFirst)) return false;
        int batches = (int)source.size(0), channels = (int)source.size(1), frames = (int)source.size(2);
        int height = (int)source.size(3), width = (int)source.size(4), area = height * width;
        int planes = (int)target.size(1), length = (int)target.size(2);
        long repetitions = 4L * time * planes / channels;
        int offset = 0;
        for (int b = 0; b < batches; b++)
        for (int index = 0; index < planes * length; index++)
        {
            ct.ThrowIfCancellationRequested();
            int channel = targetTimeFirst ? index % planes : index / length;
            int frame = targetTimeFirst ? index / planes : index % length;
            int extended = frame + time - 1;
            int t = extended / time;
            for (int phase = 0; phase < 2; phase++)
            {
                long first = ((long)channel * time + extended % time) * 4 + phase * 2;
                int left = Offset((int)(first / repetitions));
                int right = Offset((int)((first + 1) / repetitions));
                int row = offset + phase * 2 * width;
                for (int y = 0; y < area; y += width, row += 4 * width)
                    Interleave(output.Slice(row, 2 * width), input.Slice(left + y, width), input.Slice(right + y, width));
            }
            offset += area * 4;

            int Offset(int c) => (b * frames * channels + (sourceTimeFirst ? t * channels + c : c * frames + t)) * area;
        }
        return true;
    }

    private static bool Dense(Tensor x, out Span<float> pixels, out bool timeFirst)
    {
        pixels = default;
        timeFirst = !x.is_contiguous();
        if (!x.is_cpu() || x.dtype != ScalarType.Float32 || x.requires_grad ||
            x.numel() is < 1 or > int.MaxValue / sizeof(float)) return false;
        var packed = timeFirst ? x.transpose(1, 2) : x;
        if (!packed.is_contiguous()) return false;
        pixels = MemoryMarshal.Cast<byte, float>(packed.bytes);
        return true;
    }

    private static void Interleave(Span<float> target, ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        int start = 0;
        if (Sse.IsSupported)
        {
            var a = MemoryMarshal.Cast<float, Vector128<float>>(left);
            var b = MemoryMarshal.Cast<float, Vector128<float>>(right);
            var result = MemoryMarshal.Cast<float, Vector128<float>>(target);
            for (int i = 0; i < a.Length; ++i)
            {
                result[2 * i] += Sse.UnpackLow(a[i], b[i]);
                result[2 * i + 1] += Sse.UnpackHigh(a[i], b[i]);
            }
            start = a.Length * Vector128<float>.Count;
        }
        for (int i = start; i < left.Length; ++i)
        {
            target[2 * i] += left[i];
            target[2 * i + 1] += right[i];
        }
    }
}
