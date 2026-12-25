using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class RotaryContextTests
{
    private static DecoderConfig Config(int boundary = 6) => new()
    {
        ModelType = "llama", HiddenSize = 32, VocabSize = 64, NumAttentionHeads = 4,
        NumKeyValueHeads = 2, IntermediateSize = 64, NumHiddenLayers = 2, MaxPositionEmbeddings = 48,
        PartialRotaryFactor = .75, OriginalMaxPositionEmbeddings = boundary,
        RopeScaling = JsonSerializer.SerializeToElement(new
        {
            type = "longrope", short_factor = new[] { 1, 2, 4 }, long_factor = new[] { 3, 5, 7 }
        })
    };

    [Fact]
    public void RotaryBandsSurviveAssignmentsAndKeepUnequalQueryAndKeyWidths()
    {
        var config = Config();
        config.Validate();
        var copy = JsonSerializer.Deserialize<DecoderConfig>(JsonSerializer.Serialize(config))!;
        Assert.Equal(copy.Shape, config.Shape);
        var shape = copy.Shape;
        Assert.Equal(6, shape.RotaryChannels);
        Assert.Equal(32, shape.QueryWidth);
        Assert.Equal(16, shape.KeyValueWidth);
        var scaling = Assert.IsType<RotaryScaling>(shape.Scaling);
        Assert.Equal(Math.Sqrt(1 + Math.Log(8) / Math.Log(6)), scaling.AttentionScale, 14);
        Assert.Equal(.2d, scaling.Frequency(shape, 1, .4d));
        Assert.Equal(.08d, scaling.Frequency(shape, 1, .4d, true));
        Assert.Throws<InvalidDataException>(() => (config with { PartialRotaryFactor = 1 }).Validate());
        Assert.Throws<InvalidDataException>(() => (config with { PartialRotaryFactor = .625 }).Validate());
        Assert.Throws<InvalidDataException>(() => Config(0).Validate());
        Assert.Throws<InvalidDataException>(() => Config(64).Validate());
        Assert.Throws<InvalidDataException>(() => (config with
        {
            RopeScaling = JsonSerializer.SerializeToElement(new
            {
                type = "longrope", short_factor = new[] { 1, 0, 3 }, long_factor = new[] { 4, 5, 6 }
            })
        }).Validate());
    }

    [Fact]
    public void ExtendedContextOnlyAppearsOnDecodeRequests()
    {
        var normal = new DecoderRequest(DecoderOp.Decode, Guid.NewGuid(), Tokens: [3]);
        var extended = normal with { ExtendedContext = true };
        var first = DecoderCodec.Encode(normal);
        var second = DecoderCodec.Encode(extended);
        Assert.Equal(first.Length, second.Length);
        Assert.True(DecoderCodec.ReadRequest(second).ExtendedContext);
        Assert.Throws<InvalidDataException>(() => DecoderCodec.Encode(extended with { Op = DecoderOp.Forward }));
        int offset = Enumerable.Range(0, first.Length).Single(i => first[i] != second[i]);
        var reply = DecoderCodec.Encode(new DecoderReply(TokenId: 2), 0);
        reply[offset] |= second[offset];
        Assert.Throws<InvalidDataException>(() => DecoderCodec.ReadReply(reply, out _));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(4, 8)]
    public async Task RebuildsExactlyOnceOnCrossingWithIndependentSequences(int slots, int chunk)
    {
        var config = Config();
        var work = new Workload(24, chunk, slots, InferenceOnly: true);
        var a = new RecordingStage(new(config, work, new(0, 1)));
        var b = new RecordingStage(new(config, work, new(1, 1)));
        await using var pipeline = new DecoderPipeline([a, b]);
        int[][] prompts = [[1, 2], [4, 3, 2, 1], [6, 5, 4, 3, 2, 1], [8, 7, 6, 5, 4, 3, 2, 1]];
        List<BatchToken> responses = [];
        await foreach (var token in pipeline.GenerateBatchAsync(prompts, 4)) responses.Add(token);
        Assert.Equal(16, responses.Count);
        foreach (var (index, prompt) in prompts.Index())
        {
            Assert.Equal(Enumerable.Range(0, 4), responses.Where(t => t.Sequence == index).Select(t => t.Position));
            var id = a.Log.Single(r => r.Position == 0 && r.ExtendedContext == (prompt.Length > 6) &&
                r.Tokens?.FirstOrDefault() == prompt[0]).Session;
            var input = a.Log.Where(r => r.Session == id).ToArray();
            Assert.Equal(input.Select(r => (r.Op, r.Position, r.ExtendedContext)),
                b.Log.Where(r => r.Session == id).Select(r => (r.Op, r.Position, r.ExtendedContext)));
            bool crosses = prompt.Length <= 6 && prompt.Length + 3 > 6;
            Assert.Equal(crosses ? 2 : 1, input.Count(r => r.Op == DecoderOp.Release));
            int[] continuation = [.. prompt, 27, 27, 27];
            var decode = input.Where(r => r.Op == DecoderOp.Decode);
            Assert.Equal(prompt.Length > 6 ? [] : continuation[..Math.Min(6, continuation.Length)],
                decode.Where(r => !r.ExtendedContext).SelectMany(r => r.Tokens!));
            Assert.Equal(continuation.Length > 6 ? continuation : [],
                decode.Where(r => r.ExtendedContext).SelectMany(r => r.Tokens!));
        }
    }

    private sealed class RecordingStage(StageDefinition definition) : IDecoderStage
    {
        public StageDefinition Definition => definition;
        internal List<DecoderRequest> Log { get; } = [];

        public ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var decoded = DecoderCodec.ReadRequest(DecoderCodec.Encode(request, compact: true));
            Log.Add(decoded);
            return ValueTask.FromResult(decoded.Op == DecoderOp.Release || decoded.SkipProjection
                ? new DecoderReply()
                : definition.First
                    ? new DecoderReply(Activations: new float[decoded.Tokens!.Length * definition.Config.HiddenSize])
                    : new DecoderReply(TokenId: 27, Score: 1));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
