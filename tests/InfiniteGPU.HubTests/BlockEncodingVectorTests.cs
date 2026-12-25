using System.Runtime.Intrinsics.X86;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class BlockEncodingVectorTests
{
    [Theory]
    [InlineData(0, 0x7f)]
    [InlineData(1, 0x80)]
    [InlineData(2, 0xff)]
    public void NvFp4ChecksBothGroupsAndTheUnpairedTail(int malformed, byte code)
    {
        byte[] source = Enumerable.Repeat((byte)0x93, 24).ToArray();
        byte[] scales = [0x38, 0x40, 0x44];
        var target = new float[48];
        BlockMatrixReader.DecodeNvFp4(source, scales, .25f, target);
        for (int i = 0; i < target.Length; i++)
            Assert.Equal((i % 2 == 0 ? 1.5f : -.5f) * .25f * (1 + i / 16), target[i]);
        scales[malformed] = code;
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeNvFp4(source, scales, .25f, target));
    }

    [Fact]
    public void MxFp8MatchesEveryFiniteExponentAndMantissaIncludingSubnormals()
    {
        var codes = new byte[256];
        var actual = new float[codes.Length];
        var expected = new float[codes.Length];
        for (int exponent = 0; exponent < 255; ++exponent)
        {
            for (int i = 0; i < codes.Length; i++)
            {
                float value = (float)Math.ScaleB(FloatEight(i), exponent - 127);
                codes[i] = float.IsFinite(value) ? (byte)i : (byte)0;
                expected[i] = float.IsFinite(value) ? value : 0;
            }
            BlockMatrixReader.DecodeMxFp8(codes, Enumerable.Repeat((byte)exponent, 8).ToArray(), actual);
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData(BlockEncoding.NvFp4, 1, 16)]
    [InlineData(BlockEncoding.NvFp4, 17, 112)]
    [InlineData(BlockEncoding.MxFp8, 1, 32)]
    [InlineData(BlockEncoding.MxFp8, 17, 224)]
    public void SplitValuesAndScalesMatchFullRowsPartialRowsAndDirectProducts(BlockEncoding type, int rows, int columns)
    {
        string payload = Path.GetTempFileName(), metadata = Path.GetTempFileName();
        try
        {
            var random = new Random(625);
            bool packed = type == BlockEncoding.NvFp4;
            int width = packed ? columns / 2 : columns;
            int groups = columns / (packed ? 16 : 32);
            var values = new byte[13 + rows * width];
            random.NextBytes(values);
            if (!packed)
                for (int i = 13; i < values.Length; ++i)
                    if ((values[i] & 127) == 127) values[i] = 0;
            var scales = new byte[19 + rows * groups];
            const float multiplier = .00007f, calibration = .00012f;
            BitConverter.GetBytes(multiplier).CopyTo(scales, 3);
            BitConverter.GetBytes(calibration).CopyTo(scales, 7);
            for (int i = 19; i < scales.Length; i++)
                scales[i] = (byte)(packed ? random.Next(127) : random.Next(110, 125));
            File.WriteAllBytes(payload, values);
            File.WriteAllBytes(metadata, scales);
            var slices = new List<WeightSlice>
            {
                new("test.weight", payload, 13, rows * width, packed ? "U8" : "F8_E4M3", [rows, width]),
                new(packed ? "test.weight_scale" : "test.weight_scale_inv", metadata, 19, rows * groups,
                    packed ? "F8_E4M3" : "U8", [rows, groups])
            };
            if (packed)
            {
                slices.Add(new("test.weight_scale_2", metadata, 3, 4, "F32", []));
                slices.Add(new("test.input_scale", metadata, 7, 4, "F32", [1]));
            }
            using var reader = new BlockMatrixReader(new BlockMatrixIndex(slices).For("test.weight")!);
            Assert.Equal(packed ? calibration : null, reader.ActivationScale);
            var expected = new float[rows * columns];
            for (int i = 0; i < expected.Length; i++)
            {
                if (packed)
                {
                    int nibble = (values[13 + i / 2] >> (4 * (i % 2))) & 15;
                    float group = (float)FloatEight(scales[19 + i / 16]) * multiplier;
                    expected[i] = FloatFour(nibble) * group;
                }
                else expected[i] = (float)Math.ScaleB(FloatEight(values[13 + i]), scales[19 + i / 32] - 127);
            }
            var actual = new float[expected.Length];
            reader.ReadRows(0, rows, actual, default);
            Assert.Equal(expected, actual);
            var tail = new float[columns];
            reader.ReadRows(rows - 1, 1, tail, default);
            Assert.Equal(expected[^columns..], tail);
            Assert.Equal(Avx2.IsSupported, reader.SupportsBFloat16);
            MatrixReaderChecks.VerifyBFloat16Rows(reader, actual, 0, rows);
            MatrixReaderChecks.VerifyWindow(reader, expected);
            Assert.Throws<OperationCanceledException>(() => reader.ReadRows(0, rows, actual, new(true)));
            var input = Enumerable.Range(0, columns).Select(_ => random.NextSingle() - .5f).ToArray();
            var output = new float[rows];
            bool direct = reader.TryMultiply(input, output, default);
            Assert.Equal(Avx2.IsSupported && Fma.IsSupported, direct);
            if (!direct) return;
            for (int row = 0; row < rows; row++)
            {
                double sum = 0;
                for (int j = 0; j < columns; j++) sum += (double)input[j] * expected[row * columns + j];
                Assert.InRange(Math.Abs(output[row] - sum), 0, 1e-5 * Math.Max(1, Math.Abs(sum)));
            }
            Assert.Throws<OperationCanceledException>(() => reader.TryMultiply(input, output, new(true)));
            Assert.Throws<ArgumentException>(() => reader.TryMultiply(input, input.AsSpan(0, rows), default));
            float[] pair = [.. input, .. input.Reverse()];
            var paired = new float[2 * rows];
            var other = new float[rows];
            Assert.True(reader.TryMultiply(pair.AsSpan(columns), other, default));
            Assert.True(reader.TryMultiply(pair, paired, default));
            Assert.Equal(output, paired[..rows]);
            Assert.Equal(other, paired[rows..]);
            Assert.Throws<OperationCanceledException>(() => reader.TryMultiply(pair, paired, new(true)));
            Assert.Throws<ArgumentException>(() => reader.TryMultiply(pair, output, default));
            int oversized = reader.MaxBatch + 1;
            Assert.Throws<ArgumentException>(() => reader.TryMultiply(new float[columns * oversized], new float[rows * oversized], default));
            Assert.Throws<ArgumentException>(() => reader.TryMultiply(pair, pair.AsSpan(0, 2 * rows), default));
            MatrixReaderChecks.VerifyBatches(reader, random);
        }
        finally
        {
            File.Delete(payload);
            File.Delete(metadata);
        }
    }

    private static double FloatEight(int code)
    {
        int value = code & 127, exponent = value / 8;
        if (value == 127) return double.NaN;
        double magnitude = exponent == 0 ? value / 512d : (1 + value % 8 / 8d) * Math.Pow(2, exponent - 7);
        return (code & 128) == 0 ? magnitude : -magnitude;
    }

    private static float FloatFour(int code)
    {
        int exponent = code / 2 % 4;
        double magnitude = exponent == 0 ? code % 2 * .5 : (1 + code % 2 * .5) * Math.Pow(2, exponent - 1);
        return (float)(code < 8 ? magnitude : -magnitude);
    }
}
