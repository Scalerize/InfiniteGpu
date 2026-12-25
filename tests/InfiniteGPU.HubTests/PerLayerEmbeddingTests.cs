using System.Text.Json;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class PerLayerEmbeddingTests
{
    // Public I64 buffers in shard 33 of Qwen4-35B-A3B, revision c93e56b8.
    private static readonly PerLayerEmbedding Shape = new([1], 3, 8, 2048, 4, 1250028, 128, 248044);
    private static readonly long[] Multipliers = [23703573157769, 20109073645365, 8052911324071];
    private static readonly long[] Sizes = [10000019, 10000079, 10000103, 10000121, 10000139, 10000141, 10000169, 10000189,
            10000223, 10000229, 10000247, 10000253, 10000261, 10000271, 10000303, 10000339];
    private static readonly long[] Offsets = [0, 10000019, 20000098, 30000201, 40000322, 50000461, 60000602, 70000771,
            80000960, 90001183, 100001412, 110001659, 120001912, 130002173, 140002444, 150002747];

    [Fact]
    public void IndependentStageDescriptionsCompareLayerNumbersByValue()
    {
        var copy = JsonSerializer.Deserialize<PerLayerEmbedding>(JsonSerializer.SerializeToUtf8Bytes(Shape));
        Assert.NotNull(copy);
        Assert.NotSame(Shape.Layers, copy.Layers);
        Assert.Equal(Shape, copy);
        Assert.Equal(Shape.GetHashCode(), copy.GetHashCode());
        Assert.NotEqual(Shape, copy with { Layers = [3] });
        Assert.NotEqual(Shape, copy with { SingleTable = true });
    }

    [Fact]
    public void IndicesMatchIndependentIntegerReferenceAndKeepSequenceBoundaries()
    {
        var index = new NGramRows(Shape, Multipliers, Offsets, Sizes);
        var entries = new long[Shape.Heads];
        index.Fill([1024], [11, 791], entries, default);
        int[] expected = [9923828, 17788288, 21562368, 34628651, 47896912, 54939264, 63792723, 74701609,
            89705725, 99120311, 107498485, 117002999, 123043817, 135651170, 140413308, 159035336];
        Assert.Equal(expected, entries.Select(v => (int)(v >> 32)));
        var plain = new int[Shape.Heads];
        index.Fill([1024], [11, 791], plain, default);
        Assert.Equal(expected, plain);
        Assert.Equal(Enumerable.Range(0, 16), entries.Select(v => (int)v));
        Assert.Equal(127, expected[^1] / Shape.RowsPerPart);
        index.Fill([1024], [791, 248044], entries, default);
        int[] padded = [5050952, 17210584, 20934783, 34050293, 49584736, 58867606, 60850085, 71722181,
            82158799, 93504137, 107060194, 118085848, 120439822, 130682579, 141299096, 156772012];
        Assert.Equal(padded, entries.Select(v => (int)(v >> 32)));
        index.Fill([1024], [], entries, default);
        Assert.Equal(padded, entries.Select(v => (int)(v >> 32)));
        var packed = new long[4 * Shape.Heads];
        index.Fill([791, 248044, 1024, 791], [], packed, default);
        Assert.Equal(padded, packed.Skip(32).Take(16).Select(v => (int)(v >> 32)));
        Assert.Throws<OperationCanceledException>(() => index.Fill([1024], [], entries, new(true)));
    }

    [Fact]
    public void NoncontiguousOrUnboundedHeadsAreRejectedBeforeLookup()
    {
        var offsets = (long[])Offsets.Clone();
        offsets[5]--;
        Assert.Throws<InvalidDataException>(() => new NGramRows(Shape, Multipliers, offsets, Sizes));
        Assert.Throws<InvalidDataException>(() => new NGramRows(Shape with { Parts = 127 }, Multipliers, Offsets, Sizes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LayoutBindsTablesByNumericIndicesAndIncludesScaleAndKernelSizes(bool single)
    {
        const string prefix = "model.layers.1.";
        var shape = single ? Shape with { SingleTable = true, RowsPerPart = Shape.Rows, Parts = 1 } : Shape;
        var parameters = WeightLayout.PerLayerIndex(shape, prefix)
            .Concat(WeightLayout.PerLayer(shape, prefix, 2048, 4)).ToArray();
        var storage = parameters.OrderBy(t => t.Name, StringComparer.Ordinal).ToDictionary(t => t.Name,
            t => new WeightSlice(t.Name, "", 0, t.StorageBytes(2), t.StorageType ?? "BF16", t.Dimensions));
        Assert.Equal(40960917504, storage.Values.Where(s => PerLayerEmbedding.IsTable(s.Name)).Sum(t => t.Length));
        Assert.Equal(280, storage.Values.Where(t => t.DType == "I64").Sum(t => t.Length));
        var config = JsonSerializer.SerializeToElement(new
        {
            ngram_size = 3, heads_per_ngram = 8, ple_layer_ids = new[] { 2 }, ple_embed_dim = 2048,
            ple_conv_kernel_size = 4, split_ngram_parts = 128, eos_token_id = 248044, vocab_size = 248320,
            num_hidden_layers = 40, hidden_size = 2048, hc_count = 4
        });
        var actual = Assert.IsType<PerLayerEmbedding>(PerLayerEmbedding.Read(config, "model.", storage));
        Assert.True(actual.Applies(1));
        Assert.False(actual.Applies(0));
        Assert.Equal(single, actual.SingleTable);
        Assert.Equal(shape.Parts, actual.Parts);
        Assert.Equal(9, actual.History);
        Assert.Equal(128, actual.RowWidth);
        var noLayers = JsonSerializer.SerializeToElement(new { ple_layer_ids = Array.Empty<int>() });
        Assert.Throws<InvalidDataException>(() => PerLayerEmbedding.Read(noLayers, "model.", storage));
        const string sizes = prefix + "ple.ple_embedding.ngram_heads_vocab_sizes";
        var header = storage[sizes];
        storage[sizes] = header with { DType = "F32", Length = header.Length / 2 };
        Assert.Throws<InvalidDataException>(() => PerLayerEmbedding.Read(config, "model.", storage));
        storage[sizes] = header;
        string name = actual.TableName(prefix, actual.Parts - 1) + ".weight";
        storage.Remove(name);
        Assert.Throws<InvalidDataException>(() => PerLayerEmbedding.Read(config, "model.", storage));
    }
}
