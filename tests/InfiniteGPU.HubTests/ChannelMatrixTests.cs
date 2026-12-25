using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ChannelMatrixTests
{
    private const int Inputs = 96;
    private const int Outputs = 64;
    private const int GroupSize = 27;

    [Theory]
    [InlineData(2, PackingOrder.Gptq, "F16")]
    [InlineData(3, PackingOrder.Gptq, "BF16")]
    [InlineData(3, PackingOrder.GptqIndex, "F32")]
    [InlineData(4, PackingOrder.GptqIndex, "F16")]
    [InlineData(4, PackingOrder.GptqIndexV2, "BF16")]
    [InlineData(4, PackingOrder.AwqGemm, "F32")]
    [InlineData(4, PackingOrder.AwqGemm, "F16")]
    [InlineData(8, PackingOrder.GptqIndex, "BF16")]
    [InlineData(8, PackingOrder.GptqV2, "F32")]
    public void ReadsPackedAxesIndependentlyAtEveryWordAndGroupBoundary(int bits, PackingOrder order, string type)
    {
        using var sample = new Checkpoint(bits, order, type);
        using var reader = new ChannelMatrixRows(sample.Shape, sample);
        Assert.True(reader.Transposed);
        Assert.Equal(Inputs, reader.Rows);
        Assert.Equal(Outputs, reader.Columns);
        foreach (var (first, count) in new[] { (0, Inputs), (10, 12), (31, 57), (Inputs - 1, 1), (64, 0), (15, 54) })
        {
            var output = new float[count * Outputs];
            reader.ReadRows(first, count, output, default);
            Assert.Equal(sample.Expected.AsSpan(first * Outputs, output.Length).ToArray(), output);
        }
        var vector = Enumerable.Range(0, Inputs).Select(i => (i % 7 - 3) * .125f).ToArray();
        var result = Enumerable.Repeat(17f, Outputs).ToArray();
        if (reader.TryMultiply(vector, result, default))
        {
            for (int j = 0; j < Outputs; j++)
            {
                float expected = 0;
                for (int i = 0; i < Inputs; i++) expected += vector[i] * sample.Expected[i * Outputs + j];
                Assert.Equal(expected, result[j]);
            }
            Assert.Throws<OperationCanceledException>(() => reader.TryMultiply(vector, result, new(true)));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadRows(Inputs, 1, new float[Outputs], default));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadRows(5, 1, new float[Outputs - 1], default));
        Assert.Throws<OperationCanceledException>(() => reader.ReadRows(0, 1, new float[Outputs], new(true)));
    }

    [Theory]
    [InlineData(2, PackingOrder.Gptq)]
    [InlineData(3, PackingOrder.GptqIndex)]
    [InlineData(4, PackingOrder.GptqIndexV2)]
    [InlineData(4, PackingOrder.AwqGemm)]
    [InlineData(8, PackingOrder.GptqV2)]
    public void ReadBufferIncludesEveryStartingBitAndIncompleteTile(int bits, PackingOrder order)
    {
        var format = new GroupedPacking(bits, 64, "F16", order);
        foreach (var width in new[] { 64, 6144, 250016, 1048576 })
        foreach (var count in new[] { 1, 7, 17, 256, 4096 })
        foreach (bool multiply in new[] { false, true })
        {
            var tile = ChannelTile.For(format, count, width, multiply);
            long required = 0;
            for (int first = 0; first < 32; first++)
            {
                long words = ((first + tile.Rows) * bits + 31) / 32 - first * bits / 32;
                long codes = order == PackingOrder.AwqGemm ? tile.Rows * (long)width / 2 : words * width * 4;
                long indexes = format.Indexed ? tile.Rows * 8L : 0;
                required = Math.Max(required, codes + indexes + (multiply ? 12L : 8L) * width);
            }
            Assert.Equal(required, tile.Bytes);
            Assert.True(tile.PooledBytes >= required);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChargeWidePackedVocabularyOnlyToTheStageThatProjectsIt(bool stream)
    {
        const int mib = 1 << 20;
        var shape = new TransformerShape(2, 128, 384, 4, 2, 32, mib, 512, false, false, 10000, 1e-5);
        var tensors = WeightLayout.ForStage(shape, new(0, 2), false).ToArray();
        int n = tensors.Length;
        int head = Array.FindIndex(tensors, t => t.Name == shape.HeadName);
        var pack = new PackingTable(new byte[n], new int[n]) { Orders = new byte[n] };
        pack.Bits[head] = 4;
        pack.Groups[head] = 32;
        pack.Orders[head] = (byte)PackingOrder.Gptq;
        var types = Enumerable.Repeat((byte)GgmlType.F16, n).ToArray();
        var wide = new DecoderStorage(types, false, false) { Packing = pack };
        var baseline = new DecoderStorage(types, false, false) { Packing = new(new byte[n], new int[n]) };
        long Size(DecoderStorage storage, int i) =>
            storage.ResidentBytes(shape with { Storage = storage }, new(i, 1), i == 1, 4, stream);
        Assert.Equal(Size(baseline, 0), Size(wide, 0));
        // Each read rents 16 MiB for a 12 MiB packed strip, vs the ordinary 4 MiB allowance.
        Assert.Equal(12L * mib, Size(wide, 1) - Size(baseline, 1));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MaxValue)]
    public void RejectsGroupIndexesOutsideTheScaleTable(int index)
    {
        using var sample = new Checkpoint(3, PackingOrder.GptqIndex, "F16");
        var slice = sample.Resolve("layer.g_idx");
        using (var file = File.OpenWrite(slice.File))
        {
            file.Position = slice.Offset;
            file.Write(BitConverter.GetBytes(index));
        }
        using var reader = new ChannelMatrixRows(sample.Shape, sample);
        Assert.Throws<InvalidDataException>(() => reader.ReadRows(0, 1, new float[Outputs], default));
    }

    [Theory]
    [InlineData("awq", 4, false)]
    [InlineData("gptq", 3, true)]
    [InlineData("gptq", 2, false)]
    public void SchemaUsesLogicalDimensionsAndEveryPhysicalSliceExactlyOnce(string method, int bits, bool indexed)
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 128, IntermediateSize = 384, NumHiddenLayers = 4,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 512, VocabSize = 1024,
            TieWordEmbeddings = true
        };
        var description = JsonSerializer.SerializeToElement(new
        {
            model_type = "future-architecture", num_attention_heads = 4, max_position_embeddings = 512,
            quantization_config = new { quant_method = method, bits, group_size = GroupSize, desc_act = indexed }
        });
        var packing = new GroupedPacking(bits, GroupSize, "F16",
            method == "awq" ? PackingOrder.AwqGemm : indexed ? PackingOrder.GptqIndex : PackingOrder.Gptq);
        var source = new Dictionary<string, WeightSlice>();
        foreach (var tensor in WeightLayout.ForStage(config.Shape, new(0, 4), false))
        {
            if (tensor.Dimensions.Length == 1 || tensor.Name == WeightLayout.Embedding) Add(tensor with { StorageType = "BF16" });
            else
            {
                var physical = packing.Physical(tensor);
                Add(physical);
                foreach (var parameter in packing.Parameters(physical)) Add(parameter);
            }
        }
        var schema = TensorSchema.Bind(description, source.Values);
        Assert.NotNull(schema.Decoder);
        var model = JsonSerializer.Deserialize<DecoderConfig>(JsonSerializer.Serialize(schema.Decoder))!;
        model.Validate();
        Assert.Equal(schema.Decoder.Storage, model.Storage);
        var layout = schema.Network.Measure(source.Values, 0, model);
        long bytes = source.Values.Sum(s => s.Length);
        Assert.Equal(bytes, PipelinePlanner.ModelBytes(model.Shape, 4));
        Assert.Equal(bytes, layout.Blocks.Sum(b => b.Transfer));
        Assert.Equal(PipelinePlanner.ModelBytes(config.Shape, 4), layout.Blocks.Sum(b => b.Resident));
        var needed = new HashSet<string>();
        foreach (var range in new LayerRange[] { new(0, 2), new(2, 1), new(3, 1) })
        {
            long length = 0;
            foreach (var item in WeightLayout.ForStage(model.Shape, range, true))
            {
                Assert.True(needed.Add(item.Name));
                var original = source[item.Name];
                original.Validate(item);
                length += original.Length;
            }
            Assert.Equal(length, PipelinePlanner.StoredBytes(model.Shape, new(64, 32, ReturnToEmbedding: true), range));
        }
        Assert.Equal(source.Count, needed.Count);
        source.Remove(source.Keys.First(k => k.EndsWith(".qzeros", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => TensorSchema.Bind(description, source.Values));

        void Add(TensorShape t) => source.Add(t.Name, new(t.Name, "part", 0, t.StorageBytes(4), t.StorageType!, t.Dimensions));
    }

    private sealed class Checkpoint : IWeights, IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("channels-");
        private readonly Dictionary<string, WeightSlice> _index = new(StringComparer.Ordinal);
        public float[] Expected { get; } = new float[Inputs * Outputs];
        public TensorShape Shape { get; }

        public Checkpoint(int bits, PackingOrder order, string type)
        {
            bool awq = order == PackingOrder.AwqGemm;
            bool indexed = order is PackingOrder.GptqIndex or PackingOrder.GptqIndexV2;
            int extra = order is PackingOrder.Gptq or PackingOrder.GptqIndex ? 1 : 0;
            var format = new GroupedPacking(bits, GroupSize, type, order);
            Shape = format.Physical(new("layer.weight", [Outputs, Inputs]));
            var parameters = format.Parameters(Shape).ToArray();
            int mask = (1 << bits) - 1;
            var random = new Random(bits * 157);
            int[] codes = Enumerable.Range(0, Inputs * Outputs).Select(_ => random.Next(mask + 1)).ToArray();
            int[] indexes = Enumerable.Range(0, Inputs).Select(i => (indexed ? i * 31 % Inputs : i) / GroupSize).ToArray();
            int[] zeros = Enumerable.Range(0, 4 * Outputs).Select(_ => random.Next(mask + 1)).ToArray();
            float[] scales = Enumerable.Range(0, 4 * Outputs).Select(i => (i % 19 - 8) * 0.125f).ToArray();
            for (int i = 0; i < Inputs; i++)
            for (int j = 0; j < Outputs; j++)
            {
                int k = indexes[i] * Outputs + j;
                Expected[i * Outputs + j] = scales[k] * (codes[i * Outputs + j] - (zeros[k] + extra));
            }
            byte[] weight = new byte[Inputs * Outputs * bits / 8];
            byte[] packedZeros = new byte[4 * Outputs * bits / 8];
            int[] packedOrder = [0, 2, 4, 6, 1, 3, 5, 7];
            for (int j = 0; j < Outputs; j++)
            {
                int output = awq ? j / 8 * 8 + packedOrder[j % 8] : j;
                for (int g = 0; g < 4; g++)
                    Write(packedZeros, zeros[g * Outputs + output], k => (g * Outputs + j) * bits + k);
                for (int i = 0; i < Inputs; i++)
                    Write(weight, codes[i * Outputs + output], k =>
                    {
                        if (awq) return (i * Outputs + j) * bits + k;
                        int position = i * bits + k;
                        return ((position / 32) * Outputs + j) * 32 + position % 32;
                    });
            }
            var coefficients = new byte[scales.Length * (type == "F32" ? 4 : 2)];
            for (int i = 0; i < scales.Length; i++)
            {
                if (type == "F32") BinaryPrimitives.WriteSingleLittleEndian(coefficients.AsSpan(4 * i), scales[i]);
                else if (type == "F16") BinaryPrimitives.WriteHalfLittleEndian(coefficients.AsSpan(2 * i), (Half)scales[i]);
                else BinaryPrimitives.WriteUInt16LittleEndian(coefficients.AsSpan(2 * i),
                    (ushort)(BitConverter.SingleToUInt32Bits(scales[i]) >> 16));
            }
            Add(Shape, weight);
            Add(parameters[0], coefficients);
            Add(parameters[1], packedZeros);
            if (indexed) Add(parameters[2], indexes.SelectMany(BitConverter.GetBytes).ToArray());

            void Write(byte[] target, int value, Func<int, int> position)
            {
                for (int k = 0; k < bits; k++)
                {
                    int bit = position(k);
                    target[bit / 8] |= (byte)(((value >> k) & 1) << (bit % 8));
                }
            }

            void Add(TensorShape t, byte[] bytes)
            {
                string path = Path.Combine(_root.FullName, t.Name);
                using var file = File.Create(path);
                file.WriteByte(0x5a);
                _index.Add(t.Name, new(t.Name, path, file.Position, bytes.Length, t.StorageType!, t.Dimensions));
                file.Write(bytes);
            }
        }

        public WeightSlice Resolve(string name) => _index[name];
        public void Dispose() => _root.Delete(true);
    }
}
