using System.Buffers.Binary;
using InfiniteGPU.Compute.Models;
using Xunit;
using static InfiniteGPU.HubTests.GgmlFixture;

namespace InfiniteGPU.HubTests;

public sealed partial class GgmlVectorTests
{
    [Theory]
    [InlineData(GgmlType.Q4_0, 0)]
    [InlineData(GgmlType.Q4_1, 2)]
    [InlineData(GgmlType.Q5_0, 0)]
    [InlineData(GgmlType.Q5_1, 2)]
    [InlineData(GgmlType.Q8_0, 0)]
    [InlineData(GgmlType.Q8_1, 0)]
    [InlineData(GgmlType.Q2_K, 82)]
    [InlineData(GgmlType.Q3_K, 108)]
    [InlineData(GgmlType.Q4_K, 2)]
    [InlineData(GgmlType.Q5_K, 2)]
    [InlineData(GgmlType.Q6_K, 208)]
    [InlineData(GgmlType.Q8_K, 0)]
    [InlineData(GgmlType.Q1_0, 0)]
    [InlineData(GgmlType.Q2_0, 0)]
    [InlineData(GgmlType.TQ1_0, 52)]
    [InlineData(GgmlType.PTQ1_0, 26)]
    [InlineData(GgmlType.TQ2_0, 64)]
    [InlineData(GgmlType.IQ4_XS, 0)]
    [InlineData(GgmlType.IQ4_NL, 0)]
    public void NonFiniteScaleFailsInEveryProjectionPath(GgmlType type, int offset)
    {
        var block = GgmlBlock.For(type);
        var packed = new byte[block.Bytes * 2];
        var output = new float[block.Elements * 2];
        foreach (float invalid in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
        {
            var tail = packed.AsSpan(block.Bytes + offset);
            if (type == GgmlType.Q8_K) BinaryPrimitives.WriteSingleLittleEndian(tail, invalid);
            else WriteHalf(tail, invalid);
            Assert.Throws<InvalidDataException>(() => GgmlQuantization.Unpack(type, packed, output));
            if (!GgmlVector.Supports(type)) continue;
            Assert.Throws<InvalidDataException>(() => GgmlVector.Unpack(type, packed, output));
            Assert.Throws<InvalidDataException>(() => GgmlVector.UnpackBFloat16(type, packed, new ushort[output.Length]));
            Assert.Throws<InvalidDataException>(() => GgmlVector.Multiply(type, packed, output, new float[1]));
        }
    }

    [Fact]
    public void ScalarFloatEightUsesExactFiniteValuesAndRejectsBothNanCodes()
    {
        byte[] source = Enumerable.Range(0, 256).Where(i => (i & 127) != 127).Select(i => (byte)i).ToArray();
        float[] actual = new float[source.Length];
        GgmlQuantization.Unpack(GgmlType.F8_E4M3, source, actual);
        for (int i = 0; i < source.Length; i++)
        {
            int bits = source[i], exponent = bits >> 3 & 15, mantissa = bits & 7;
            double magnitude = exponent == 0 ? mantissa / 512d : (1 + mantissa / 8d) * Math.Pow(2, exponent - 7);
            float expected = (float)(bits >= 128 ? -magnitude : magnitude);
            Assert.Equal(BitConverter.SingleToUInt32Bits(expected), BitConverter.SingleToUInt32Bits(actual[i]));
        }
        foreach (byte invalid in new byte[] { 127, 255 })
            Assert.Throws<InvalidDataException>(() => GgmlQuantization.Unpack(GgmlType.F8_E4M3, [0, invalid], new float[2]));
        Assert.Throws<InvalidDataException>(() => GgmlQuantization.Unpack(GgmlType.I8, source, actual));
    }

    [Theory]
    [InlineData(GgmlType.F32, "F32")]
    [InlineData(GgmlType.F16, "F16")]
    [InlineData(GgmlType.Bf16, "BF16")]
    public void DenseGgmlRowsUseTheirOwnPrecision(GgmlType type, string dtype)
    {
        float[] original = [0, -4.5f, 10, .125f, -.75f, -48, .0078125f, 64.5f, 1024];
        int bytes = checked((int)GgmlBlock.For(type).RowBytes(original.Length));
        var packed = new byte[bytes + 7];
        int index = 7;
        foreach (float value in original)
        {
            var target = packed.AsSpan(index);
            if (type == GgmlType.F32) BinaryPrimitives.WriteSingleLittleEndian(target, value);
            else if (type == GgmlType.F16) WriteHalf(target, value);
            else BinaryPrimitives.WriteUInt16LittleEndian(target, (ushort)(BitConverter.SingleToUInt32Bits(value) >> 16));
            index += GgmlBlock.For(type).Bytes;
        }
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, packed);
            using var source = new DenseMatrixRows(new("a", path, 7, bytes, dtype, [3, 3]));
            var decoded = new float[6];
            source.ReadRows(1, 2, decoded, default);
            Assert.Equal(original[3..], decoded);
            Assert.Equal(type == GgmlType.Bf16, source.SupportsBFloat16);
            MatrixReaderChecks.VerifyBFloat16Rows(source, decoded, 1, 2);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PartialBlocksCannotReachRegisterLoads()
    {
        foreach (var type in Enum.GetValues<GgmlType>())
        {
            var block = GgmlBlock.For(type);
            if (block.Elements == 1) continue;
            var packed = new byte[block.Bytes - 1];
            Assert.Throws<InvalidDataException>(() => block.RowBytes(block.Elements + 1));
            Assert.Throws<InvalidDataException>(() => GgmlQuantization.Unpack(type, packed, new float[block.Elements]));
            if (!GgmlVector.Supports(type)) continue;
            Assert.Throws<InvalidDataException>(() => GgmlVector.Unpack(type, packed, new float[block.Elements]));
            Assert.Throws<InvalidDataException>(() => GgmlVector.UnpackBFloat16(type, packed, new ushort[block.Elements]));
            Assert.Throws<InvalidDataException>(() => GgmlVector.Multiply(type, packed, new float[block.Elements], new float[1]));
        }
    }
}
