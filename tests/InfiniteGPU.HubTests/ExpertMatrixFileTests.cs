using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ExpertMatrixFileTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BorrowedViewsCannotReadOtherExpertsAndReleaseTheFileOnClose(bool quantized)
    {
        const int rows = 3, width = 32, available = 2, total = 3, offset = 37;
        int stride = quantized ? 18 : width * sizeof(float);
        byte[] content = new byte[offset + stride * rows * available];
        var random = new Random(537);
        var reference = new float[available * rows * width];
        for (int i = 0; i < available * rows; i++)
        {
            Span<float> values = reference.AsSpan(i * width, width);
            Span<byte> data = content.AsSpan(offset + stride * i, stride);
            if (quantized) GgmlFixture.Pack(GgmlType.Q4_0, random, data, values);
            else
            {
                for (int k = 0; k < values.Length; k++) values[k] = random.NextSingle() - 0.5f;
                MemoryMarshal.AsBytes(values).CopyTo(data);
            }
        }
        // Deliberately omit the last expert. Reading the first two must not touch the absent data.
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, content);
            var weight = new WeightSlice("net.experts.up_proj", path, offset, total * rows * stride,
                quantized ? "U8" : "F32", [total, rows, quantized ? stride : width]);
            using var batch = new ExpertMatrixFile(weight, quantized ? GgmlType.Q4_0 : GgmlType.F32);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var buffer = new float[rows * width];
            foreach (int i in new[] { 1, 0, 0, 1 })
            {
                using var matrix = batch.Open(i);
                Assert.Equal(rows, matrix.Rows);
                Assert.Equal(width, matrix.Columns);
                Assert.Throws<OperationCanceledException>(() => matrix.ReadRows(0, rows, buffer, cancelled.Token));
                matrix.ReadRows(0, rows, buffer, default);
                Assert.Equal(reference.AsSpan(i * buffer.Length, buffer.Length).ToArray(), buffer);
                Assert.Throws<ArgumentOutOfRangeException>(() => matrix.ReadRows(1, rows, buffer, default));
            }
            using (var missing = batch.Open(2))
                Assert.Throws<EndOfStreamException>(() => missing.ReadRows(0, rows, buffer, default));
            Assert.Throws<ArgumentOutOfRangeException>(() => batch.Open(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => batch.Open(total));
            batch.Dispose();
            Assert.Throws<ObjectDisposedException>(() => batch.Open(0));
            using var released = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ASharedShardKeepsOneHandleAndOutOfBudgetFilesRemainReadable()
    {
        var first = Path.GetTempFileName();
        var second = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(first, MemoryMarshal.AsBytes<float>([1f, 2f, 3f, 4f]).ToArray());
            File.WriteAllBytes(second, MemoryMarshal.AsBytes<float>([5f, 6f]).ToArray());
            using var pool = new ExpertFiles(1);
            Assert.Equal(0, pool.Count);
            Verify(first, 0, 1, 2);
            Verify(first, 8, 3, 4);
            Verify(second, 0, 5, 6);
            using var separate = File.Open(second, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            pool.Dispose();
            Assert.Equal(0, pool.Count);
            Assert.Throws<ObjectDisposedException>(() => pool.Borrow(first));
            using var released = File.Open(first, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            void Verify(string path, long offset, float a, float b)
            {
                var weight = new WeightSlice("net.experts.1.down_proj.weight", path, offset, 8, "F32", [1, 2]);
                using var file = new ExpertMatrixFile(weight, GgmlType.F32, pool);
                using var matrix = file.Open(0);
                var result = new float[2];
                matrix.ReadRows(0, 1, result, default);
                Assert.Equal(new[] { a, b }, result);
                Assert.Equal(1, pool.Count);
            }
        }
        finally { File.Delete(first); File.Delete(second); }
    }

    [Fact]
    public void IndividualExpertIsNotOpenedWhenUnselected()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var weight = new WeightSlice("net.experts.1.down_proj.weight", path, 0, 16, "F32", [2, 2]);
        using var lazy = new ExpertMatrixFile(weight, GgmlType.F32);
        Assert.Throws<FileNotFoundException>(() => lazy.Open(0));
        lazy.Dispose();
        Assert.Throws<ObjectDisposedException>(() => lazy.Open(0));
    }
}
