using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class RowPackingTests
{
    private const int Rows = 9;
    private const int Columns = 384;
    private const string Name = "branch.weight";

    [Theory]
    [InlineData(1, 24)]
    [InlineData(2, 32)]
    [InlineData(3, 64)]
    [InlineData(4, 128)]
    [InlineData(5, 32)]
    [InlineData(6, 64)]
    [InlineData(7, 24)]
    [InlineData(8, 128)]
    public void LogicalRowsAndDotProductsMatchIndependentlyPackedBits(int bits, int group)
    {
        foreach (string type in new[] { "F16", "BF16", "F32" })
        {
            var format = new GroupedPacking(bits, group, type);
            using var test = new Fixture(format, separate: type == "BF16");
            Assert.Equal(format, GroupedPacking.Bind(test.Logical, test.Resolve(Name), test.Files));
            var block = BlockMatrix.Grouped(test.Physical, test);
            using var reader = new BlockMatrixReader(block);
            Assert.Equal(Rows, reader.Rows);
            Assert.Equal(Columns, reader.Columns);
            Assert.Equal(test.Files.Values.Sum(t => t.Length), block.Bytes);
            float[] output = new float[Columns * 5];
            reader.ReadRows(2, 5, output, default);
            Assert.Equal(test.Expected.AsSpan(Columns * 2, output.Length).ToArray(), output);
            MatrixReaderChecks.VerifyBFloat16Rows(reader, output, 2, 5);
            MatrixReaderChecks.VerifyWindow(reader, test.Expected);
            Assert.Throws<OperationCanceledException>(() => reader.ReadRows(2, 5, output, new(true)));
            float[] vector = Enumerable.Range(0, Columns).Select(v => (v % 17 - 8) * 0.125f).ToArray();
            float[] dots = new float[Rows];
            if (reader.TryMultiply(vector, dots, default))
            {
                MatrixReaderChecks.VerifyBatches(reader, new Random(bits * 128 + group));
                for (int row = 0; row < Rows; row++)
                {
                    double dot = 0;
                    for (int j = 0; j < Columns; j++) dot += vector[j] * test.Expected[Columns * row + j];
                    Assert.Equal((float)dot, dots[row]);
                }
            }
            else
            {
                Assert.False(reader.SupportsBFloat16 && System.Runtime.Intrinsics.X86.Fma.IsSupported);
                Assert.Equal(1, reader.MaxBatch);
            }
        }
    }

    [Fact]
    public void ReadWindowVisitsOnlyTheAssignedRowsInAllThreeFiles()
    {
        using var test = new Fixture(new(5, 64, "BF16"), separate: true);
        const int first = 2, count = 4;
        // The unassigned suffix is physically unavailable, even though its shape
        // is known from the original metadata.
        foreach (var t in test.Files.Values)
        {
            using var stream = File.OpenWrite(t.File);
            stream.SetLength(t.Offset + (first + count) * (t.Length / Rows));
        }
        using var reader = new BlockMatrixReader(BlockMatrix.Grouped(test.Physical, test));
        using var window = Assert.IsType<PackedRowWindow>(PackedRowWindow.Open(reader, first, count, 1));
        var result = new float[count * Columns];
        window.ReadRows(first, count, result, default);
        Assert.Equal(test.Expected.AsSpan(first * Columns, result.Length).ToArray(), result);
        Assert.Equal(1, window.Fills);
        Assert.Throws<EndOfStreamException>(() =>
            reader.ReadRows(first + count, 1, new float[Columns], default));
        using var incomplete = Assert.IsType<PackedRowWindow>(PackedRowWindow.Open(reader, first, count + 1, 1));
        for (int attempt = 0; attempt < 2; attempt++)
            Assert.Throws<EndOfStreamException>(() => incomplete.ReadRows(first, 1, new float[Columns], default));
        Assert.Equal(0, incomplete.Fills);
    }

    [Fact]
    public void IndexOfGroupedExpertsCanBeReadIndependently()
    {
        using var test = new Fixture(new(5, 64, "BF16"), separate: true, stacked: true);
        var block = BlockMatrix.Grouped(test.Physical, test);
        for (int i = 0; i < 3; i++)
        {
            using var reader = new BlockMatrixReader(block.Select(i, 3));
            float[] output = new float[Columns * 3];
            reader.ReadRows(0, 3, output, default);
            Assert.Equal(test.Expected.AsSpan(i * output.Length, output.Length).ToArray(), output);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => block.Select(0, 4));
    }

    [Theory]
    [InlineData("branch.scales")]
    [InlineData("branch.biases")]
    public void NonFiniteParameterOrMissingShardIsRejected(string name)
    {
        using var test = new Fixture(new(4, 32, "F32"), separate: true);
        var tensor = test.Resolve(name);
        using (var stream = File.OpenWrite(tensor.File))
        {
            stream.Position = tensor.Offset;
            stream.Write(BitConverter.GetBytes(float.NaN));
        }
        using var reader = new BlockMatrixReader(BlockMatrix.Grouped(test.Physical, test));
        Assert.Throws<InvalidDataException>(() => reader.ReadRows(0, 1, new float[Columns], default));
        test.Files[name] = tensor with { DType = "BF16" };
        Assert.Throws<InvalidDataException>(() => GroupedPacking.Bind(test.Logical, test.Resolve(Name), test.Files));
        test.Files.Remove(name);
        Assert.Throws<InvalidDataException>(() => GroupedPacking.Bind(test.Logical, test.Resolve(Name), test.Files));
    }

    [Fact]
    public void PerMatrixOverrideMustMatchTheGroupGeometry()
    {
        using var test = new Fixture(new(6, 64, "F16"));
        long[] Shape(object settings) => GroupedPacking.ReadRows(
            JsonSerializer.SerializeToElement(new { quantization = settings }), test.Resolve(Name), test.Files).Logical.Dimensions;
        Assert.Equal(test.Logical.Dimensions, Shape(new { bits = 4, branch = new { bits = 6, group_size = 64 } }));
        Assert.Throws<InvalidDataException>(() => Shape(new { bits = 6, group_size = 32 }));
        Assert.Throws<NotSupportedException>(() => Shape(new { bits = 6, mode = "mxfp4" }));
        Assert.Throws<NotSupportedException>(() => Shape(new { bits = "6" }));
        Assert.Throws<NotSupportedException>(() => Shape(new { bits = 0 }));
    }

    [Fact]
    public void StageManifestsIncludeOnlyAssignedCoefficientsAndRetainTheSameLayoutOnTheWire()
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 128, IntermediateSize = 384, NumHiddenLayers = 6, NumAttentionHeads = 4,
            NumKeyValueHeads = 2, MaxPositionEmbeddings = 512, VocabSize = 1024, TieWordEmbeddings = true
        };
        var modules = new JsonObject();
        var all = WeightLayout.ForStage(config.Shape, new(0, 6), false)
            .SelectMany((t, i) => Packed(t, i)).ToDictionary(t => t.Name);
        var description = JsonSerializer.SerializeToElement(new
        {
            model_type = "renamed", num_attention_heads = 4, max_position_embeddings = 512, quantization = modules
        });
        Assert.Throws<NotSupportedException>(() =>
            TensorSchema.Bind(JsonSerializer.SerializeToElement(new { model_type = "renamed" }), all.Values));
        var bound = TensorSchema.Bind(description, all.Values.Reverse().ToArray()).Decoder!;
        var model = JsonSerializer.Deserialize<DecoderConfig>(JsonSerializer.Serialize(bound))!;
        model.Validate();
        Assert.Equal(bound.Storage, model.Storage);
        var job = new Workload(64, 16, AdapterRank: 4, ReturnToEmbedding: true);
        long bytes = all.Values.Sum(s => s.Length);
        Assert.Equal(bytes, PipelinePlanner.ModelBytes(model.Shape, 4));
        var network = new PipelineNetwork(PipelineFamily.Causal, 6, 128, 384, 4, 512);
        var layout = network.Measure(all.Values, 0, model);
        Assert.Equal(bytes, layout.Blocks.Sum(b => b.Transfer));
        Assert.Equal(PipelinePlanner.ModelBytes(config.Shape, 4), layout.Blocks.Sum(b => b.Resident));
        foreach (var range in new LayerRange[] { new(0, 1), new(1, 2), new(3, 3) })
        {
            long stored = 0;
            foreach (var expected in WeightLayout.ForStage(model.Shape, range, true))
            {
                Assert.True(all.Remove(expected.Name, out var item));
                item.Validate(expected);
                stored += item.Length;
            }
            Assert.Equal(stored, PipelinePlanner.StoredBytes(model.Shape, job, range));
        }
        Assert.Empty(all);

        IEnumerable<WeightSlice> Packed(TensorShape t, int index)
        {
            if (t.Dimensions.Length == 1 || index % 5 == 3)
            {
                yield return Slice(t with { StorageType = "BF16" });
                yield break;
            }
            var format = new GroupedPacking(2 + index % 7, index % 2 == 0 ? 32 : 64, index % 3 == 0 ? "F16" : "F32");
            modules[t.Name[..^7]] = new JsonObject { ["bits"] = format.Bits, ["group_size"] = format.GroupSize };
            var packed = format.Physical(t);
            yield return Slice(packed);
            yield return Slice(format.Side(packed, "scales"));
            yield return Slice(format.Side(packed, "biases"));
        }

        static WeightSlice Slice(TensorShape t) => new(t.Name, "file", 0, t.StorageBytes(4), t.StorageType!, t.Dimensions);
    }

    private sealed class Fixture : IWeights, IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("affine-");
        public TensorShape Logical { get; }
        public TensorShape Physical { get; }
        public Dictionary<string, WeightSlice> Files { get; } = new(StringComparer.Ordinal);
        public float[] Expected { get; } = new float[Rows * Columns];

        public Fixture(GroupedPacking format, bool separate = false, bool stacked = false)
        {
            Logical = new(Name, stacked ? [3, Rows / 3, Columns] : [Rows, Columns]);
            Physical = format.Physical(Logical);
            byte[] data = new byte[Physical.StorageBytes(4)];
            var scales = format.Side(Physical, "scales");
            byte[] multipliers = new byte[scales.StorageBytes(4)];
            byte[] biases = new byte[multipliers.Length];
            int bits = format.Bits;
            var random = new Random(bits * 29);
            for (int g = 0; g < Expected.Length / format.GroupSize; g++)
            {
                float scale = (g % 11 - 5) / 32f, bias = (g % 17 - 8) / 16f;
                Store(multipliers, g, scale);
                Store(biases, g, bias);
                for (int j = 0; j < format.GroupSize; j++)
                {
                    int i = g * format.GroupSize + j, code = random.Next(1 << bits);
                    Expected[i] = code * scale + bias;
                    for (int b = 0; b < bits; b++)
                    {
                        int bit = i * bits + b;
                        data[bit / 8] |= (byte)(((code >> b) & 1) << (bit % 8));
                    }
                }
            }
            Add(Physical, data);
            Add(scales, multipliers);
            Add(format.Side(Physical, "biases"), biases);

            void Store(byte[] target, int g, float value)
            {
                if (format.ScaleType == "F16") BinaryPrimitives.WriteHalfLittleEndian(target.AsSpan(2 * g), (Half)value);
                else if (format.ScaleType == "BF16")
                    BinaryPrimitives.WriteUInt16LittleEndian(target.AsSpan(2 * g), (ushort)(BitConverter.SingleToUInt32Bits(value) >> 16));
                else BinaryPrimitives.WriteSingleLittleEndian(target.AsSpan(4 * g), value);
            }

            void Add(TensorShape t, byte[] bytes)
            {
                string path = Path.Combine(_root.FullName, separate ? t.Name : "data");
                using var file = File.Open(path, FileMode.Append, FileAccess.Write);
                file.WriteByte(0x5a);
                Files.Add(t.Name, new(t.Name, path, file.Position, bytes.Length, t.StorageType!, t.Dimensions));
                file.Write(bytes);
            }
        }

        public WeightSlice Resolve(string name) => Files[name];
        public void Dispose() => _root.Delete(true);
    }
}
