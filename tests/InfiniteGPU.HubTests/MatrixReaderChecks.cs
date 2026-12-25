using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

internal static class MatrixReaderChecks
{
    internal static void VerifyWindow(BlockMatrixReader reader, float[] expected)
    {
        int width = reader.Columns;
        Assert.Null(PackedRowWindow.Open(reader, 0, reader.Rows, reader.Rows));
        if (reader.Rows < 4) return;
        int count = reader.Rows - 2;
        using var window = Assert.IsType<PackedRowWindow>(PackedRowWindow.Open(reader, 1, count, 1));
        var target = new float[count * width];
        for (int i = 0; i < count; i++)
            window.ReadRows(i + 1, 1, target.AsSpan(i * width, width), default);
        Assert.Equal(expected[width..^width], target);
        VerifyBFloat16Rows(window, target, 1, count);
        Assert.Equal(1, window.Fills);
        Assert.Throws<ArgumentOutOfRangeException>(() => window.ReadRows(0, count, target, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.ReadRows(2, count, target, default));
        Assert.Throws<OperationCanceledException>(() => window.ReadRows(1, count, target, new(true)));
        window.Dispose();
        Assert.Throws<ObjectDisposedException>(() => window.ReadRows(1, count, target, default));

        using var small = new PackedRowWindow(reader, 0, reader.Rows, 3);
        var actual = new float[expected.Length];
        small.ReadRows(0, reader.Rows, actual, default);
        Assert.Equal((reader.Rows + 2) / 3, small.Fills);
        Assert.Equal(expected, actual);
        var ordinary = new float[actual.Length];
        reader.ReadRows(0, reader.Rows, ordinary, default);
        Assert.True(MemoryMarshal.AsBytes(ordinary.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));
        VerifyBFloat16Rows(small, ordinary, 0, reader.Rows);
    }

    internal static void VerifyBatches(BlockMatrixReader reader, Random random)
    {
        int stride = reader.Rows + 5;
        for (int batch = 2; batch <= reader.MaxBatch; batch++)
        {
            var input = Enumerable.Range(0, reader.Columns * batch).Select(_ => random.NextSingle() - .5f).ToArray();
            var output = Enumerable.Repeat(42f, (batch - 1) * stride + reader.Rows).ToArray();
            var expected = output.ToArray();
            for (int i = 0; i < batch; i++)
                Assert.True(reader.TryMultiply(input.AsSpan(i * reader.Columns, reader.Columns),
                    expected.AsSpan(i * stride, reader.Rows), default));
            Assert.True(reader.TryMultiplyBatch(input, output, default, stride));
            Assert.Equal(expected, output);
            Assert.Throws<ArgumentException>(() => reader.TryMultiplyBatch(input, output, default, stride - 1));
            Assert.Throws<OperationCanceledException>(() => reader.TryMultiplyBatch(input, output, new(true), stride));
        }
    }

    internal static void VerifyBFloat16Rows(IBFloat16Rows reader, float[] original, int first, int count)
    {
        var buffer = Enumerable.Repeat((ushort)0xabcd, original.Length + 2).ToArray();
        if (!reader.SupportsBFloat16)
        {
            Assert.Throws<NotSupportedException>(() => reader.ReadBFloat16Rows(first, count, buffer.AsSpan(1, original.Length), default));
            return;
        }
        reader.ReadBFloat16Rows(first, count, buffer.AsSpan(1, original.Length), default);
        Assert.Equal(0xabcd, buffer[0]);
        Assert.Equal(0xabcd, buffer[^1]);
        for (int i = 0; i < original.Length; i++)
        {
            uint bits = BitConverter.SingleToUInt32Bits(original[i]);
            uint upper = bits >> 16, lower = bits & 65535;
            if (lower > 32768 || lower == 32768 && (upper & 1) != 0) ++upper;
            Assert.Equal((ushort)upper, buffer[i + 1]);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadBFloat16Rows(first, count, buffer, default));
        Assert.Throws<OperationCanceledException>(() =>
            reader.ReadBFloat16Rows(first, count, buffer.AsSpan(1, original.Length), new(true)));
    }
}
