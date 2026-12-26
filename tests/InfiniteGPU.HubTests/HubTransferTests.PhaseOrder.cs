using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public void ForwardPhasePackingKeepsTheOriginalReservationAndVisitsEachGroupOnce(bool streams, bool experts, bool rows)
    {
        var stage = RoutedStage(streams, experts, rows);
        var model = stage.Config.Shape;
        var cost = WeightPhasePlan.Measure(model, stage.Workload, stage.Layers);
        long total = PipelinePlanner.StoredBytes(model, stage.Workload, stage.Layers);
        long step = Math.Max(1, (total - cost.MinimumBytes) / 80);
        // A training layout keeps the original declaration order and requires
        // a whole expert bank. Compare the permanent choices wherever both fit.
        var training = stage with { Workload = stage.Workload with { AdapterRank = 2 } };
        long trainingMinimum = WeightPhasePlan.Measure(model, training.Workload, stage.Layers).MinimumBytes;
        for (long limit = cost.MinimumBytes; limit < total; limit += step)
        {
            var plan = new WeightPhasePlan(stage, limit);
            if (limit >= trainingMinimum)
            {
                var baseline = new WeightPhasePlan(training, limit);
                Assert.Equal(baseline.Permanent.Select(t => t.Name), plan.Permanent.Select(t => t.Name));
            }
            Assert.InRange(plan.FixedBytes + plan.LargestBytes, cost.MinimumBytes, limit);
            Assert.Equal(total - plan.FixedBytes, WeightPhasePlan.ReloadBytes(model, stage.Workload, stage.Layers, limit));
            var visits = ForwardVisits(stage, plan).ToArray();
            Assert.Equal(Enumerable.Range(0, plan.Count), visits.Order());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateStreamedTablesAndRoutedBanksTransferExactlyOncePerForwardPass(bool rows)
    {
        var stage = RoutedStage(true, true, rows);
        var fixture = RankFixture.From(stage.Config);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, fixture.File)));
        using var hub = new HubClient(handler);
        long minimum = PipelinePlanner.DiskBytes(stage.Config.Shape, stage.Workload, stage.Layers);
        long capacity = minimum + (rows ? 12000 : 45000);
        string directory = Target(0);
        using var cache = new TensorCache(_directory, capacity);
        var manifest = await cache.ManifestAsync(hub, fixture.Model, stage, default);
        Assert.Equal(2, handler.Requests.Count);
        handler.Requests.Clear();
        var host = await cache.OpenPhasesAsync(hub, manifest, Memory, directory, default);
        var worker = new WeightPhasePlan(stage, host.Capacity);
        Assert.Equal(host.Count, worker.Count);
        Assert.Equal(rows, worker.Intervals.Length > 0);
        foreach (int phase in ForwardVisits(stage, worker))
        {
            await host.LoadAsync(phase, default);
            var expected = phase < worker.Groups.Length ? worker.Groups[phase] : worker.Find(phase).Shapes(phase);
            var archive = SafeTensorArchive.ReadPhase(directory, expected);
            Assert.True(worker.FixedBytes + archive.Tensors.Sum(t => t.Length) + CachedBytes() <= capacity);
        }
        long size = fixture.Weights.Sum(t => t.Length);
        Assert.Equal(size, host.Transfer.AssignedBytes);
        Assert.Equal(size, host.Transfer.NetworkBytes);
        // A repeated phase, an input-dependent skip, or a fresh header request
        // would create either an overlap or a hole in the physical source.
        long offset = fixture.Weights[0].Offset;
        foreach (var request in handler.Requests.OrderBy(t => t.From))
        {
            Assert.Equal(offset, request.From);
            offset = request.To + 1;
        }
        Assert.Equal(fixture.File.LongLength, offset);
    }

    private static StageDefinition RoutedStage(bool streams, bool experts, bool rows)
    {
        var config = new DecoderConfig
        {
            ModelType = experts ? ExpertGeometry.Implementation : "qwen3", NumHiddenLayers = 4,
            HiddenSize = 64, IntermediateSize = 32, VocabSize = 128, MaxPositionEmbeddings = 128,
            NumAttentionHeads = 4, NumKeyValueHeads = 2, Dtype = "bfloat16",
            Experts = experts ? new(8, 2, 32, 32, "eeee", ExpertPacking.FusedGateUp, true, "silu",
                WeightSuffix: false, QueryKeyNorm: true) : null,
            Delta = new("riri", 2, 4, 16, 4, 8)
            {
                Prefix = "decoder.", RawParameters = true, Index = new(8, 16, 2, 4),
                Streams = streams ? new(4, 8, new([1], 3, 2, 64, 3, 160, 12, 1)) : null
            }
        };
        var layers = new LayerRange(0, config.NumHiddenLayers);
        var types = WeightLayout.ForStage(config.Shape, layers, false)
            .Select(t => (byte)(t.StorageType == "I64" ? GgmlType.I64 : GgmlType.Bf16)).ToArray();
        config = config with { Storage = new(types, false, false) };
        var job = new Workload(16, 8, SourceWeightBytes: 2)
            { StreamWeights = true, PhaseWeights = true, SliceWeightRows = rows };
        return new(config, job, layers);
    }

    private static IEnumerable<int> ForwardVisits(StageDefinition stage, WeightPhasePlan plan)
    {
        var model = stage.Config.Shape;
        var weights = WeightLayout.ForStage(model, stage.Layers, false).ToArray();
        var order = new List<string> { WeightLayout.Tokens(model) };
        for (int i = 0; i < model.Layers; i++)
        {
            string layer = model.LayerPrefix + i + ".";
            foreach (string part in new[] { "ple.", "attn_hyper_connection.", "linear_attn.", "self_attn.",
                         "mlp_hyper_connection.", "mlp.gate.", "mlp.experts.", "mlp.shared_expert.", "mlp.shared_expert_gate.",
                         "mlp.gate_proj.", "mlp.up_proj.", "mlp.down_proj." })
                order.Add(layer + part);
        }
        order.Add(model.LayerRoot + "hyper_connection_mixer.");
        order.Add(model.HeadName);
        int previous = WeightPhasePlan.Fixed;
        foreach (string prefix in order)
        foreach (var weight in weights.Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal)))
        {
            int first = plan.Part(weight.Name);
            if (first == WeightPhasePlan.Fixed) continue;
            var intervals = plan.RowsFor(weight.Name);
            if (intervals != null && intervals.Tensor.Name != weight.Name) continue;
            for (int part = first; part < (intervals?.End ?? first + 1); part++)
            {
                if (previous == part) continue;
                previous = part;
                yield return part;
            }
        }
    }
}
