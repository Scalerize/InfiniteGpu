using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class FloatingPackingTests
{
    [Theory]
    [InlineData("nvfp4", 4, 16, PackingOrder.NvFp4)]
    [InlineData("mxfp4", 4, 32, PackingOrder.MxFp4)]
    [InlineData("mxfp8", 8, 32, PackingOrder.MxFp8)]
    public void ReadsPackedExpertByRowsWithOneScalePerGroup(string mode, int bits, int group, PackingOrder order)
    {
        const int rows = 8, width = 128;
        using var file = new Fixture();
        byte[] codes = new byte[rows * width * bits / 8];
        byte[] scales = new byte[rows * width / group];
        var random = new Random(bits + group);
        random.NextBytes(codes);
        if (bits == 8)
            for (int i = 0; i < codes.Length; i++)
                if ((codes[i] & 127) == 127) codes[i]--;
        for (int i = 0; i < scales.Length; i++)
            scales[i] = (byte)(mode == "nvfp4" ? 51 + i % 12 : 123 + i % 8);
        var values = file.Add("stack.weight", codes, "U32", [2, rows / 2, width * bits / 32]);
        file.Add("stack.scales", scales, "U8", [2, rows / 2, width / group]);
        var config = JsonSerializer.SerializeToElement(new { quantization = new { mode, bits, group_size = group } });
        var (logical, format) = GroupedPacking.ReadRows(config, values, file.Items);
        Assert.Equal([2L, rows / 2, width], logical.Dimensions);
        Assert.Equal(order, format.Order);
        var matrix = format.Physical(logical);
        Assert.Single(format.Parameters(matrix));
        var entire = BlockMatrix.Grouped(matrix, file);
        Assert.Equal(codes.Length + scales.Length, entire.Bytes);
        using var reader = new BlockMatrixReader(entire.Select(1, 2));
        float[] expected = new float[rows / 2 * width];
        ReadOnlySpan<float> levels = [0, 0.5f, 1, 1.5f, 2, 3, 4, 6];
        for (int i = 0; i < expected.Length; i++)
        {
            int index = i + expected.Length;
            int code = bits == 4 ? codes[index / 2] >> (4 * (index % 2)) & 15 : codes[index];
            float value = bits == 4 ? levels[code & 7] * (code >= 8 ? -1 : 1) : Number(code);
            int scale = scales[index / group];
            expected[i] = value * (mode == "nvfp4" ? Number(scale) : MathF.Pow(2, scale - 127));
        }
        float[] actual = new float[width * 2];
        reader.ReadRows(1, 2, actual, default);
        Assert.Equal(expected[width..(width * 3)], actual);
        MatrixReaderChecks.VerifyBFloat16Rows(reader, actual, 1, 2);
        MatrixReaderChecks.VerifyWindow(reader, expected);
        float[] x = Enumerable.Repeat(0.5f, width).ToArray();
        float[] dots = new float[rows / 2];
        if (reader.TryMultiply(x, dots, default))
        {
            for (int row = 0; row < dots.Length; row++)
                Assert.Equal(expected.Skip(row * width).Take(width).Sum(v => v * 0.5f), dots[row]);
            float[] opposite = x.Select(v => -v).ToArray();
            var pair = new float[rows];
            Assert.True(reader.TryMultiply([.. x, .. opposite], pair, default));
            Assert.Equal(dots, pair[..dots.Length]);
            Assert.Equal(dots.Select(v => -v), pair[dots.Length..]);
        }

        file.Items.Remove("stack.scales");
        Assert.Throws<NotSupportedException>(() => GroupedPacking.ReadRows(config, values, file.Items));

        static float Number(int code)
        {
            var exponent = code >> 3 & 15;
            float mantissa = (code & 7) / 8f;
            float value = exponent == 0 ? mantissa / 64f : MathF.Pow(2, exponent - 7) * (1 + mantissa);
            return code >= 128 ? -value : value;
        }
    }

    [Fact]
    public void ChecksEverySharedExponentAndRejectsNonFiniteRows()
    {
        var packed = new byte[16];
        var output = new float[32];
        for (int scale = 0; scale < 255; scale++)
        {
            Array.Fill(packed, (byte)0xa1);
            BlockMatrixReader.DecodeMxFp4(packed, [(byte)scale], output);
            for (int i = 0; i < 32; ++i)
                Assert.Equal(MathF.ScaleB(i % 2 == 0 ? 0.5f : -1f, scale - 127), output[i]);
        }
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeMxFp4(packed, [255], output));
        packed[^1] = 0x7f;
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeMxFp4(packed, [253], output));
        packed[^1] = 0x4c;
        Assert.Throws<InvalidDataException>(() => BlockMatrixReader.DecodeMxFp4(packed, [254], output));
    }

    [Theory]
    [InlineData("nvfp4", 4, 16)]
    [InlineData("mxfp4", 4, 32)]
    [InlineData("mxfp8", 8, 32)]
    public void ManifestsPreserveTheOrderWithoutExtraBiasFiles(string mode, int bits, int group)
    {
        var config = new DecoderConfig
        {
            ModelType = "llama", HiddenSize = 128, IntermediateSize = 384, NumHiddenLayers = 3,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, MaxPositionEmbeddings = 512,
            VocabSize = 256, TieWordEmbeddings = true
        };
        var tensors = new List<WeightSlice>();
        foreach (var t in WeightLayout.ForStage(config.Shape, new(0, 3), false))
        {
            if (t.Dimensions.Length == 1) tensors.Add(new(t.Name, "raw", 0, t.Elements * 2, "BF16", t.Dimensions));
            else
            {
                long n = t.Dimensions[0], k = t.Dimensions[1];
                tensors.Add(new(t.Name, "x", 0, n * k * bits / 8, "U32", [n, k * bits / 32]));
                tensors.Add(new(t.Name[..^6] + "scales", "y", 0, n * k / group, "U8", [n, k / group]));
            }
        }
        var description = JsonSerializer.SerializeToElement(new { model_type = "unlisted", num_attention_heads = 4,
            max_position_embeddings = 512, quantization = new { mode, bits, group_size = group } });
        var decoder = TensorSchema.Bind(description, tensors).Decoder!;
        var roundTrip = JsonSerializer.Deserialize<DecoderConfig>(JsonSerializer.Serialize(decoder))!;
        Assert.Equal(decoder.Storage, roundTrip.Storage);
        var expected = tensors.ToDictionary(t => t.Name);
        Assert.Equal(tensors.Sum(t => t.Length), PipelinePlanner.ModelBytes(roundTrip.Shape, 2));
        foreach (var range in new LayerRange[] { new(0, 2), new(2, 1) })
            foreach (var item in WeightLayout.ForStage(roundTrip.Shape, range, true))
            {
                Assert.True(expected.Remove(item.Name, out var tensor));
                tensor.Validate(item);
            }
        Assert.Empty(expected);
        var invalid = JsonSerializer.SerializeToElement(new { quantization = new { mode, bits, group_size = group * 2 } });
        Assert.Throws<InvalidDataException>(() => TensorSchema.Bind(invalid, tensors));
    }

    private sealed class Fixture : IWeights, IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fp-matrix-");
        public Dictionary<string, WeightSlice> Items { get; } = new(StringComparer.Ordinal);

        public WeightSlice Add(string name, byte[] bytes, string type, long[] dimensions)
        {
            string path = Path.Combine(_root.FullName, name);
            File.WriteAllBytes(path, bytes);
            return Items[name] = new(name, path, 0, bytes.Length, type, dimensions);
        }

        public WeightSlice Resolve(string name) => Items[name];
        public void Dispose() => _root.Delete(true);
    }
}
