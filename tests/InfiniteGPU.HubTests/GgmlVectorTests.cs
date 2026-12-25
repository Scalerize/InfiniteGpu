using System.Runtime.Intrinsics.X86;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;
using static InfiniteGPU.HubTests.GgmlFixture;

namespace InfiniteGPU.HubTests;

public sealed partial class GgmlVectorTests
{
    [Theory]
    [InlineData(GgmlType.Q4_0)]
    [InlineData(GgmlType.Q4_1)]
    [InlineData(GgmlType.Q5_0)]
    [InlineData(GgmlType.Q5_1)]
    [InlineData(GgmlType.Q8_0)]
    [InlineData(GgmlType.Q8_1)]
    [InlineData(GgmlType.Q2_K)]
    [InlineData(GgmlType.Q3_K)]
    [InlineData(GgmlType.Q4_K)]
    [InlineData(GgmlType.Q5_K)]
    [InlineData(GgmlType.Q6_K)]
    [InlineData(GgmlType.Q8_K)]
    [InlineData(GgmlType.MxFp4)]
    [InlineData(GgmlType.NvFp4)]
    [InlineData(GgmlType.Q1_0)]
    [InlineData(GgmlType.Q2_0)]
    [InlineData(GgmlType.TQ1_0)]
    [InlineData(GgmlType.PTQ1_0)]
    [InlineData(GgmlType.TQ2_0)]
    [InlineData(GgmlType.IQ4_XS)]
    [InlineData(GgmlType.IQ4_NL)]
    public void PackedProjectionMatchesTheOriginalNumbers(GgmlType type)
    {
        foreach (var (rows, groups) in new[] { (1, 1), (3, 5), (17, 7) })
        {
            var block = GgmlBlock.For(type);
            int columns = groups * block.Elements;
            int stride = groups * block.Bytes;
            int size = rows * stride;
            const int offset = 13;
            var packed = new byte[size + offset + 11];
            var original = new float[rows * columns];
            var random = new Random(231 + columns);
            for (int i = 0; i < rows * groups; i++)
                Pack(type, random, packed.AsSpan(offset + i * block.Bytes, block.Bytes),
                    original.AsSpan(i * block.Elements, block.Elements));
            var input = Enumerable.Range(0, columns).Select(_ => random.NextSingle() - .5f).ToArray();
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(path, packed);
                using var reader = new GgufMatrixRows(new("a", path, offset, size, "U8", [rows, stride]), type);
                var decoded = new float[original.Length];
                GgmlQuantization.Unpack(type, packed.AsSpan(offset, size), decoded);
                Assert.Equal(original, decoded);
                decoded.AsSpan().Fill(float.NaN);
                reader.ReadRows(0, rows, decoded, default);
                Assert.Equal(original, decoded);
                Assert.Equal(GgmlVector.Supports(type), reader.SupportsBFloat16);
                MatrixReaderChecks.VerifyBFloat16Rows(reader, decoded, 0, rows);
                if (rows > 1)
                {
                    var partial = new float[columns];
                    reader.ReadRows(rows - 1, 1, partial, default);
                    Assert.Equal(original[^columns..], partial);
                }
                Assert.Throws<OperationCanceledException>(() => reader.ReadRows(0, rows, decoded, new(true)));
                var product = new float[rows];
                bool available = reader.TryMultiply(input, product, default);
                Assert.Equal(Avx2.IsSupported && Fma.IsSupported, available);
                if (!available) continue;
                for (int i = 0; i < rows; i++)
                {
                    double exact = 0;
                    for (int k = 0; k < columns; k++) exact += (double)original[i * columns + k] * input[k];
                    Assert.InRange(Math.Abs(exact - product[i]), 0, 0.00001 * Math.Max(1, Math.Abs(exact)));
                }
                Assert.Throws<ArgumentException>(() => reader.TryMultiply(input, input.AsSpan(0, rows), default));
                Assert.Throws<ArgumentException>(() => reader.TryMultiply(input.AsSpan(1), product, default));
                Assert.Throws<OperationCanceledException>(() => reader.TryMultiply(input, product, new(true)));
            }
            finally { File.Delete(path); }
        }
    }

    [Fact]
    public void DirectProductCrossesThePackedReadBuffer()
    {
        if (!GgmlVector.Supports(GgmlType.Q8_0)) return;
        const int stride = 34 * 32, columns = 32 * 32;
        const int rows = PipelinePlanner.ConversionBufferBytes / stride + 1;
        string path = Path.GetTempFileName();
        try
        {
            byte[] data = new byte[rows * stride];
            for (int i = 0; i < rows; i++)
            {
                WriteHalf(data.AsSpan(i * stride), 1f);
                data[i * stride + 2] = (byte)(1 + i % 127);
            }
            File.WriteAllBytes(path, data);
            using var reader = new GgufMatrixRows(new("b", path, 0, data.Length, "U8", [rows, stride]), GgmlType.Q8_0);
            float[] result = new float[rows];
            Assert.True(reader.TryMultiply(Enumerable.Repeat(1f, columns).ToArray(), result, default));
            for (int i = 0; i < rows; i++) Assert.Equal((float)(1 + i % 127), result[i]);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(GgmlType.MxFp4, 255)]
    [InlineData(GgmlType.NvFp4, 127)]
    [InlineData(GgmlType.NvFp4, 128)]
    [InlineData(GgmlType.NvFp4, 255)]
    public void InvalidFourBitScaleIsRejected(GgmlType type, int code)
    {
        var block = GgmlBlock.For(type);
        var bytes = new byte[block.Bytes];
        bytes[type == GgmlType.NvFp4 ? 3 : 0] = (byte)code;
        var output = new float[block.Elements];
        Assert.Throws<InvalidDataException>(() => GgmlQuantization.Unpack(type, bytes, output));
        if (GgmlVector.Supports(type))
        {
            Assert.Throws<InvalidDataException>(() => GgmlVector.Unpack(type, bytes, output));
            Assert.Throws<InvalidDataException>(() => GgmlVector.UnpackBFloat16(type, bytes, new ushort[output.Length]));
        }
    }

    [Theory]
    [InlineData(GgmlType.MxFp4, 254)]
    [InlineData(GgmlType.NvFp4, 126)]
    public void EveryFiniteScaleAndDenormalHasTheExpectedMagnitude(GgmlType type, int last)
    {
        var block = GgmlBlock.For(type);
        var output = new float[block.Elements];
        bool nv = type == GgmlType.NvFp4;
        for (int i = 0; i <= last; i++)
        {
            var bytes = new byte[block.Bytes];
            bytes[0] = (byte)i;
            bytes[nv ? 4 : 1] = 0x91; // +0.5 and -0.5
            float half = (float)(FourBitScale(nv, i) * .5);
            GgmlQuantization.Unpack(type, bytes, output);
            Assert.Equal(half, output[0]);
            Assert.Equal(-half, output[nv ? 8 : 16]);
            if (!GgmlVector.Supports(type)) continue;
            var optimized = new float[output.Length];
            GgmlVector.Unpack(type, bytes, optimized);
            Assert.Equal(output, optimized);
        }
    }
}
