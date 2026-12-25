using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class DeltaTrainingTests
{
    [Theory]
    [InlineData(65536, 1024, 4)]
    [InlineData(32768, 128, 2)]
    [InlineData(4096, 32, 4)]
    [InlineData(4096, 1, 4)]
    public void MixedWindowsKeepOnlyTheirHistoryAndShareOneAdditionalMask(int context, int chunk, int precision)
    {
        var full = new TransformerShape(4, 256, 1024, 4, 2, 64, 4096, 262144, false, false,
            1_000_000, 1e-6, SlidingWindow: 256, WindowPattern: "ffff");
        var mixed = full with { WindowPattern = "fsfs" };
        var local = full with { WindowPattern = "ssss" };
        var job = new Workload(context, chunk, WeightBytes: precision, Frames: 2);
        var range = new LayerRange(1, 3);
        long baseline = PipelinePlanner.EstimateBytes(full, job, range);
        long columns = full.SlidingWindow - 1 + chunk;
        long saved = (long)(context - full.SlidingWindow) * full.KeyValueWidth * 2 * precision;
        long mask = chunk == 1 ? 0 : Math.Min(columns * chunk * precision, PipelinePlanner.MaximumPrefixMaskBytes);
        long joined = chunk == 1 ? 0 : columns * full.KeyValueWidth * 2 * precision;
        Assert.Equal(baseline - 2 * saved + mask + joined, PipelinePlanner.EstimateBytes(mixed, job, range));
        long localPeak = PipelinePlanner.EstimateBytes(local, job, range);
        Assert.True(localPeak < baseline);
        Assert.Equal(localPeak, PipelinePlanner.EstimateBytes(local, job with { ContextTokens = context * 2 }, range));
    }

    [Fact]
    public void RecurrentStagesNeedNoPrefixMaskAndAttentionTilesKeepOnlyOnePrefixWindow()
    {
        var shape = new TransformerShape(4, 256, 1024, 4, 2, 64, 4096, 262144, false, false,
            1_000_000, 1e-6, QueryKeyNorm: true) { Delta = new("rrra", 2, 4, 64, 4, 32) };
        var codes = WeightLayout.Enumerate(shape, new(0, 4), false).Select(_ => (byte)GgmlType.Bf16).ToArray();
        shape = shape with { Storage = new(codes, false, false) };
        var shortJob = new Workload(32768, 128, Frames: 2, SourceWeightBytes: 2) { StreamWeights = true };
        var longJob = shortJob with { ContextTokens = shape.Context };
        var recurrent = new LayerRange(1, 2);
        Assert.Equal(PipelinePlanner.EstimateBytes(shape, shortJob, recurrent),
            PipelinePlanner.EstimateBytes(shape, longJob, recurrent));
        var attention = new LayerRange(3, 1);
        long cache = 2L * shape.KeyValueWidth * (longJob.ContextTokens - shortJob.ContextTokens) * longJob.WeightBytes;
        Assert.Equal(cache, PipelinePlanner.EstimateBytes(shape, longJob, attention) -
            PipelinePlanner.EstimateBytes(shape, shortJob, attention));
        WorkerOffer[] offers = [new("recurrent", 256L << 20, 10e9, 40e6, .001),
            new("attention", 640L << 20, 10e9, 40e6, .001)];
        var plan = PipelinePlanner.Plan(shape, longJob, offers, 2);
        Assert.Equal("attention", plan.Stages[^1].Worker);
    }

    [Fact]
    public void RecurrentStrideOnlyReservesStatesOfTheLiveLayerGroup()
    {
        const int tokens = 4096;
        var delta = new DeltaGeometry("rrrarrarrararrrara", 2, 4, 64, 4, 32);
        var all = new LayerRange(0, delta.Pattern.Length);
        int total = delta.Pattern.Count(c => c == 'r');
        var complete = delta.Replay(tokens, all);
        for (int group = 1; group <= all.Count; group++)
        {
            var (width, states) = delta.Replay(tokens, all, group);
            int saved = Math.Min(group, total) * ((tokens - 1) / width);
            Assert.True(saved + width <= states);
            Assert.InRange(states, 1, complete.States);
            if (group == 1) Assert.True(states < complete.States);
            if (group >= total) Assert.Equal(complete, (width, states));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => delta.Replay(tokens, all, 0));
    }

    [Fact]
    public void ReplayBoundGrowsMonotonicallyAndCoversEveryPackedSequence()
    {
        const int layers = 40;
        var delta = new DeltaGeometry(new string('r', layers), 2, 4, 64, 4, 32);
        var prior = new int[layers + 1];
        var random = new Random(753);
        for (int tokens = 1; tokens <= 512; ++tokens)
        for (int count = 1; count <= layers; ++count)
        {
            var (width, states) = delta.Replay(tokens, new(0, count));
            Assert.InRange(width, 1, tokens);
            Assert.InRange(states, Math.Max(prior[count], prior[count - 1]), tokens);
            Assert.True(count * ((tokens - 1) / width) + width <= states);
            int saved = 0, replay = 0, left = tokens;
            while (left != 0)
            {
                int length = random.Next(1, left + 1);
                left -= length;
                saved += count * ((length - 1) / width);
                replay = Math.Max(replay, Math.Min(length, width));
            }
            Assert.True(saved + replay <= states);
            prior[count] = states;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TrainingUsesPhysicalTargetShapesAndChargesTheReplayedStates(bool joint, bool grouped)
    {
        const int layers = 8, rank = 5, tokens = 128;
        var delta = new DeltaGeometry("rrrarrra", 2, 4, 64, 4, 32, joint, joint)
            { GroupedProjections = grouped, RawParameters = true };
        var shape = new TransformerShape(layers, 256, 1024, 4, 2, 64, 4096, 4096, true, false,
            1_000_000, 1e-6, QueryKeyNorm: true) { Delta = delta };
        var logical = WeightLayout.Enumerate(shape, new(0, layers), false).ToDictionary(t => t.Name);
        shape = shape with { Storage = new(Enumerable.Repeat((byte)GgmlType.Bf16, logical.Count).ToArray(), false, false) };
        var job = new Workload(256, tokens, 2, rank, ReturnToEmbedding: true, SourceWeightBytes: 2)
            { StreamWeights = true };
        long expected = 0, previous = 0;
        for (int layer = 0; layer < layers; ++layer)
        {
            var (first, second) = AdapterLayout.Layer(shape, layer);
            foreach (var target in new[] { first, second })
            {
                Assert.Equal([target.Output, (long)target.Input], logical[target.Name + ".weight"].Dimensions);
                expected += (target.Input + target.Output) * rank;
            }
            var part = new LayerRange(0, layer + 1);
            Assert.Equal(expected, AdapterLayout.Elements(shape, part, rank));
            long memory = PipelinePlanner.EstimateBytes(shape, job, part);
            Assert.True(memory >= previous);
            long extra = delta.TrainingBytes(shape, tokens, part) * job.ConcurrentSequences;
            long checkpoints = (long)delta.Replay(tokens, part).States * delta.ValueWidth * delta.Channels * sizeof(float);
            Assert.True(memory > job.RuntimeBytes + extra);
            Assert.True(extra >= checkpoints * job.ConcurrentSequences);
            previous = memory;
        }
    }
}
