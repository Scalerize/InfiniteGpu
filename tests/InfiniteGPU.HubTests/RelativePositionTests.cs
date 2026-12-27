using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class RelativePositionTests
{
    private const int Capacity = 65536;
    private const string Root = "renamed.encoder.";
    private const string Absolute = Root + "embeddings.position_embeddings.weight";
    private const string Table = "attention.self.distance_embedding.weight";

    [Theory]
    [InlineData("relative_key", false)]
    [InlineData("relative_key", true)]
    [InlineData("relative_key_query", false)]
    [InlineData("relative_key_query", true)]
    public void TheDistanceTableDefinesTheContextWithOrWithoutAnUnusedAbsoluteTable(string role, bool redundant)
    {
        var weights = Weights();
        if (redundant) weights.Add(Matrix(Absolute, Capacity, 64));
        var schema = TensorSchema.Bind(Description(role), weights);
        var network = schema.Network;
        Assert.Equal(PipelineFamily.Encoder, network.Family);
        Assert.Equal(Capacity, network.Positions);
        Assert.Equal(role == "relative_key" ? TextPositionBias.RelativeKey : TextPositionBias.RelativeKeyQuery,
            network.TextEncoder!.Bias);
        Assert.False(network.Includes(Absolute, new(0, network.Blocks)));
        var layout = network.Measure(weights, 0);
        Assert.Equal(weights.Where(t => t.Name != Absolute).Sum(t => t.Length), layout.Blocks.Sum(b => b.Transfer));
        for (int i = 0; i < 2; i++)
        {
            var matrix = weights.Single(t => t.Name == Root + $"encoder.layer.{i}." + Table);
            Assert.Equal(2 * matrix.Length, ProjectionTiles.ResidentBytes(matrix));
            for (int block = 0; block < network.Blocks; block++)
                Assert.Equal(block == i + 1, network.Includes(matrix.Name, new(block, 1)));
        }
    }

    [Fact]
    public void MissingMalformedOrContradictoryTablesFailDuringInspection()
    {
        var config = Description("relative_key_query");
        var weights = Weights();
        weights.Add(Matrix(Absolute, Capacity, 64));
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(Description("relative_key", Capacity - 1), weights));
        int index = weights.FindIndex(t => t.Name.EndsWith(Table, StringComparison.Ordinal));
        var original = weights[index];
        weights[index] = Matrix(original.Name, 2 * Capacity, 16);
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(config, weights));
        weights[index] = Matrix(original.Name, 2 * Capacity - 1, 15);
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(config, weights));
        weights.RemoveAt(index);
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(config, weights));
    }

    [Theory]
    [InlineData("absolute", 2)]
    [InlineData("relative_key", 0)]
    [InlineData("relative_key_query", 0)]
    public void AbsolutePaddingOnlyConsumesSpaceWhenTheEncoderUsesPositionIds(string role, int reserved)
    {
        var config = JsonSerializer.SerializeToElement(new { model_type = "roberta", num_attention_heads = 4,
            position_embedding_type = role, pad_token_id = 1 });
        var weights = Weights();
        weights.Add(Matrix(Absolute, Capacity, 64));
        if (role == "absolute") weights.RemoveAll(t => t.Name.EndsWith(Table, StringComparison.Ordinal));
        var network = TensorSchema.Bind(config, weights).Network;
        Assert.Equal(reserved, network.TextEncoder!.PositionOffset);
        Assert.Equal(Capacity - reserved, network.TextEncoder.Capacity(network.Positions, Capacity));
    }

    [Theory]
    [InlineData(TextPositionBias.RelativeKey)]
    [InlineData(TextPositionBias.RelativeKeyQuery)]
    public void AQueryTileDoesNotAllocateOneEmbeddingPerQueryKeyPair(TextPositionBias bias)
    {
        const int length = 2048, tile = 128, width = 768, heads = 12;
        var encoder = new TextEncoderGeometry(0, false, bias);
        var model = new PipelineNetwork(PipelineFamily.Encoder, 2, width, width * 4, heads, length);
        long peak = encoder.Workspace(model, length, tile, 0)[1];
        long previous = (10L * length * width + (long)tile * length * (width / heads + 4 * heads + 6) +
            2L * length) * sizeof(float);
        Assert.True(peak < previous - (32L << 20));
    }

    private static JsonElement Description(string role, int? positions = null) =>
        JsonSerializer.SerializeToElement(new { model_type = "new_encoder", num_attention_heads = 4,
            position_embedding_type = role, max_position_embeddings = positions });

    private static List<WeightSlice> Weights()
    {
        var weights = new List<WeightSlice> { Matrix(Root + "embeddings.word_embeddings.weight", 1024, 64) };
        weights.Add(Vector(Root + "embeddings.LayerNorm.weight"));
        for (int i = 0; i < 2; i++)
        {
            string layer = Root + $"encoder.layer.{i}.";
            foreach (string key in new[] { "query", "key", "value" })
                weights.Add(Matrix(layer + $"attention.self.{key}.weight", 64, 64));
            weights.Add(Matrix(layer + "intermediate.dense.weight", 256, 64));
            weights.Add(Matrix(layer + "attention.output.dense.weight", 64, 64));
            weights.Add(Vector(layer + "attention.output.LayerNorm.weight"));
            weights.Add(Matrix(layer + "output.dense.weight", 64, 256));
            weights.Add(Vector(layer + "output.LayerNorm.weight"));
            weights.Add(Matrix(layer + Table, 2 * Capacity - 1, 16));
        }
        return weights;
    }

    private static WeightSlice Vector(string name) => new(name, "m", 0, 128, "F16", [64]);

    private static WeightSlice Matrix(string name, int rows, int columns) =>
        new(name, "m", 0, (long)rows * columns * 2, "F16", [rows, columns]);
}
