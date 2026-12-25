using System.Buffers.Binary;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ByteScaleTests
{
    [Theory]
    [InlineData(PackingOrder.Int8, 1, 96, 96, "BF16")]
    [InlineData(PackingOrder.Int8, 4, 32, 96, "F16")]
    [InlineData(PackingOrder.Int8, 4, 11, 37, "F32")]
    [InlineData(PackingOrder.Fp8, 1, 96, 96, "BF16")]
    [InlineData(PackingOrder.Fp8, 0, 96, 96, "F32")]
    [InlineData(PackingOrder.Fp8, 0, 37, 37, "F16")]
    [InlineData(PackingOrder.FineGrainedFp8, 3, 32, 96, "F32")]
    [InlineData(PackingOrder.FineGrainedFp8, 8, 32, 80, "BF16")]
    [InlineData(PackingOrder.FineGrainedFp8, 2, 13, 37, "F16")]
    public void ValuesAndScalesMatchAcrossRowAndTileBoundaries(PackingOrder order, int rows, int width, int columns, string type)
    {
        using var sample = new Example(order, rows, width, columns, type);
        using var reader = new BlockMatrixReader(sample.Matrix);
        Assert.Equal(columns, reader.Columns);
        Assert.Equal(sample.Expected.Length, reader.Rows * columns);
        Assert.Equal(sample.TotalBytes, sample.Matrix.Bytes);
        foreach (var (first, count) in new[] { (0, 11), (2, 8), (6, 5), (10, 1), (11, 0) })
        {
            var output = new float[count * columns];
            reader.ReadRows(first, count, output, default);
            Assert.Equal(sample.Expected.AsSpan(first * columns, output.Length).ToArray(), output);
            MatrixReaderChecks.VerifyBFloat16Rows(reader, output, first, count);
        }
        MatrixReaderChecks.VerifyWindow(reader, sample.Expected);
        var vector = Enumerable.Range(0, columns).Select(i => (i % 7 - 3) * .125f).ToArray();
        var result = new float[reader.Rows];
        if (reader.TryMultiply(vector, result, default))
        {
            for (int i = 0; i < reader.Rows; i++)
            {
                double sum = 0;
                for (int j = 0; j < columns; j++) sum += vector[j] * sample.Expected[i * columns + j];
                Assert.InRange(Math.Abs(sum - result[i]), 0, .0005);
            }
            MatrixReaderChecks.VerifyBatches(reader, new Random(width));
        }
        Assert.Throws<OperationCanceledException>(() => reader.ReadRows(0, 1, new float[columns], new(true)));
    }

    [Fact]
    public void ScaleGridRestartsAtEveryExpertEvenAcrossIncompleteBlocks()
    {
        using var sample = new Example(PackingOrder.FineGrainedFp8, 4, 16, 48, "F32", experts: 3);
        using var full = new BlockMatrixReader(sample.Matrix);
        var actual = new float[sample.Expected.Length];
        full.ReadRows(0, full.Rows, actual, default);
        Assert.Equal(sample.Expected, actual);
        for (int i = 0; i < 3; i++)
        {
            using var reader = new BlockMatrixReader(sample.Matrix.Select(i, 3));
            var part = new float[reader.Rows * reader.Columns];
            reader.ReadRows(0, reader.Rows, part, default);
            Assert.Equal(sample.Expected.AsSpan(i * part.Length, part.Length).ToArray(), part);
        }
    }

    [Fact]
    public void AnIntervalCanBeginInTheMiddleOfASharedBlock()
    {
        using var sample = new Example(PackingOrder.FineGrainedFp8, 4, 16, 48, "BF16");
        const int first = 3, count = 6;
        var matrix = sample.Interval(first, count);
        using var reader = new BlockMatrixReader(matrix);
        var data = new float[count * reader.Columns];
        reader.ReadRows(0, count, data, default);
        Assert.Equal(sample.Expected.AsSpan(first * reader.Columns, data.Length).ToArray(), data);
    }

    [Theory]
    [InlineData(0x7f)]
    [InlineData(0xff)]
    public void InvalidFp8CodesAreRejectedInBothExecutionPaths(int code)
    {
        using var sample = new Example(PackingOrder.Fp8, 1, 32, 64, "F32");
        using (var stream = File.OpenWrite(sample.Matrix.Values.File))
        {
            stream.Position = sample.Matrix.Values.Offset + 23;
            stream.WriteByte((byte)code);
        }
        using var reader = new BlockMatrixReader(sample.Matrix);
        Assert.Throws<InvalidDataException>(() => reader.ReadRows(0, 1, new float[64], default));
        if (reader.SupportsBFloat16 && System.Runtime.Intrinsics.X86.Fma.IsSupported)
            Assert.Throws<InvalidDataException>(() => reader.TryMultiply(new float[64], new float[reader.Rows], default));
    }

    private sealed class Example : IWeights, IDisposable
    {
        private const int Rows = 11;
        private const string Name = "branch.weight";
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("InfiniteGpu-ByteScales-");
        private readonly Dictionary<string, WeightSlice> _tensors = new();
        private readonly TensorShape _physical;
        internal float[] Expected { get; }
        internal BlockMatrix Matrix { get; }
        internal long TotalBytes => _tensors.Values.Sum(t => t.Length);

        public Example(PackingOrder order, int height, int width, int columns, string type, int experts = 1)
        {
            var layout = height == 0 ? ScaleLayout.Scalar : ScaleLayout.Grid;
            var packing = new GroupedPacking(8, width, type, order) { Scales = new(height, layout) };
            _physical = packing.Physical(new(Name, experts == 1 ? [Rows, columns] : [experts, Rows, columns]));
            int blockHeight = height == 0 ? Rows : height;
            int y = 1 + (Rows - 1) / blockHeight, x = 1 + (columns - 1) / width;
            var values = new byte[Rows * columns * experts];
            int unit = type == "F32" ? 4 : 2;
            var scales = new byte[x * y * experts * unit];
            Expected = new float[values.Length];
            for (int i = 0; i < x * y * experts; i++)
            {
                var bytes = scales.AsSpan(i * unit);
                float factor = Scale(i);
                if (type == "F32") BinaryPrimitives.WriteSingleLittleEndian(bytes, factor);
                else if (type == "F16") BinaryPrimitives.WriteHalfLittleEndian(bytes, (Half)factor);
                else BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)(BitConverter.SingleToUInt32Bits(factor) >> 16));
            }
            for (int i = 0; i < values.Length; i++)
            {
                int row = i / columns, column = i % columns;
                int grid = (row / Rows * y + row % Rows / blockHeight) * x + column / width;
                int code = (i * 43 + 3) & 255;
                if (order != PackingOrder.Int8 && (code & 127) == 127) code--;
                values[i] = (byte)code;
                float value = order == PackingOrder.Int8 ? (code < 128 ? code : code - 256) : Floating(code);
                Expected[i] = Scale(grid) * value;
            }
            Write(_physical, values);
            Write(packing.Parameters(_physical).Single(), scales);
            Matrix = BlockMatrix.Grouped(_physical, this);

            static float Scale(int index) => (1 + index % 13) / 64f;
            static float Floating(int code)
            {
                int exponent = (code >> 3) & 15, fraction = code & 7;
                double sign = code < 128 ? 1 : -1;
                return (float)(sign * Math.Pow(2, Math.Max(1, exponent) - 7) *
                    ((exponent == 0 ? 0 : 1) + fraction / 8d));
            }
        }

        public WeightSlice Resolve(string name) => _tensors[name];

        internal BlockMatrix Interval(int first, int count)
        {
            int width = Matrix.Columns;
            var shape = _physical with { Dimensions = [count, width] };
            WeightSlice Part(string key) => key != Name ? Resolve(key) : Matrix.Values with
            {
                Offset = Matrix.Values.Offset + first * width, Length = count * width, Dimensions = shape.Dimensions
            };
            return BlockMatrix.Grouped(shape, Part, first, Rows);
        }

        private void Write(TensorShape t, byte[] data)
        {
            string file = Path.Combine(_root.FullName, t.Name);
            File.WriteAllBytes(file, [0, 0, 0, .. data]);
            _tensors.Add(t.Name, new(t.Name, file, 3, data.Length, t.StorageType!, t.Dimensions));
        }

        public void Dispose() => _root.Delete(true);
    }
}
