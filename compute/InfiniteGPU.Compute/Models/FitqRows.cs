using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Models;

internal sealed class FitqRows : IMatrixRows
{
    private readonly FitqProjection _layout;
    private readonly SafeFileHandle _file;
    private readonly float _unit;
    private readonly int _rotation;
    private readonly byte[] _signs;
    public int Rows => _layout.Rows;
    public int Columns => _layout.Columns;

    internal FitqRows(FitqProjection layout)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
        _layout = layout;
        (_unit, _rotation) = layout.Configuration();
        _signs = new byte[layout.Signs.Length];
        _file = File.OpenHandle(layout.Values.File);
        try { TensorFile.ReadExactly(_file, _signs, layout.Signs.Offset); }
        catch { _file.Dispose(); throw; }
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
    {
        if (first < 0 || count < 0 || first > Rows - count || target.Length != (long)count * Columns)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return;
        int bytes = checked((int)_layout.Values.Dimensions[1] * sizeof(uint));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bytes);
        Span<byte> scales = stackalloc byte[16 * sizeof(ushort)];
        try
        {
            var packed = buffer.AsSpan(0, bytes);
            var words = MemoryMarshal.Cast<byte, uint>(packed);
            int stop = first + count;
            while (first < stop)
            {
                cancellation.ThrowIfCancellationRequested();
                int start = first / 16 * 16;
                TensorFile.ReadExactly(_file, packed, checked(_layout.Values.Offset + (long)(start / 16) * bytes));
                TensorFile.ReadExactly(_file, scales, checked(_layout.Scales.Offset + (long)start * 2));
                int end = Math.Min(stop, start + 16);
                for (; first < end; ++first)
                {
                    var row = target[..Columns];
                    float scale = (float)BinaryPrimitives.ReadHalfLittleEndian(scales[((first - start) * 2)..]);
                    if (!float.IsFinite(scale) || scale < 0) throw FitqProjection.Invalid();
                    var code = _layout.Code;
                    for (int i = 0; i < Columns; i += 16)
                        code.Row(words.Slice(i / 16 * code.Words, code.Words), first - start, _unit, scale, row.Slice(i, 16));
                    UndoRotation(row);
                    target = target[Columns..];
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void UndoRotation(Span<float> row)
    {
        float norm = (float)(1 / Math.Sqrt(_rotation));
        for (int width = 1; width < _rotation; width *= 2)
            for (int start = 0; start < row.Length; start += 2 * width)
                for (int j = start; j < start + width; ++j)
                {
                    float a = row[j], b = row[j + width];
                    row[j] = a + b;
                    row[j + width] = a - b;
                }
        for (int i = 0; i < row.Length; i++)
            row[i] *= (_signs[i / 8] >> (i % 8) & 1) == 0 ? norm : -norm;
    }

    public void Dispose() => _file.Dispose();
}
