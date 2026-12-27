using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.FusedAttentionFixture;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class FusedAttentionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(AttentionFormat.Explicit, 6, AttentionMask.PerHead, true, true, 4)]
    [InlineData(AttentionFormat.Explicit, 6, AttentionMask.Shared, false, true, 3)]
    [InlineData(AttentionFormat.Explicit, 3, AttentionMask.Broadcast, true, true, 4)]
    [InlineData(AttentionFormat.Explicit, 3, AttentionMask.PerHead, true, true, 4)]
    [InlineData(AttentionFormat.Explicit, 1, AttentionMask.Shared, true, true, 3)]
    [InlineData(AttentionFormat.Flat, 1, AttentionMask.Logical, true, true, 4)]
    [InlineData(AttentionFormat.Flat, 3, AttentionMask.PerHead, true, true, 3)]
    [InlineData(AttentionFormat.Flat, 6, AttentionMask.Shared, false, false, 4)]
    [InlineData(AttentionFormat.Microsoft, 6, AttentionMask.PerHead, true, true, 4)]
    [InlineData(AttentionFormat.Microsoft, 6, AttentionMask.Shared, false, false, 3)]
    [InlineData(AttentionFormat.Cross, 6, AttentionMask.PerHead, false, true, 4)]
    [InlineData(AttentionFormat.PackedKv, 6, AttentionMask.PerHead, true, true, 4)]
    [InlineData(AttentionFormat.PackedQkv, 6, AttentionMask.Broadcast, false, false, 4)]
    [InlineData(AttentionFormat.Explicit, 3, AttentionMask.PerHead, true, false, 4, 0)]
    [InlineData(AttentionFormat.Flat, 6, AttentionMask.Broadcast, true, false, 4, 0)]
    public void KernelsKeepMasksStateAndScoresInHeadOrder(AttentionFormat format, int keys,
        AttentionMask mask, bool cache, bool scores, int valueWidth, int history = 2)
    {
        const int batches = 3;
        int ranks = keys == 3 ? 2 : 4;
        var fixture = new FusedAttentionFixture(format, keys, mask, cache, scores, valueWidth, history);
        var (model, feeds) = fixture.Build();
        var reference = fixture.Build(reference: true);
        var expected = Inference.Run(reference.Program, reference.Inputs);
        var whole = Assert.Single(Compiler.CompileSource(model, feeds, 0, null, 1, default, 1,
            AttentionTests.Devices, null, canReplicateInputs: true));
        Assert.Equal(fixture.Lowered, !model.AsSpan().SequenceEqual(whole.ModelBytes));
        var direct = Inference.Run(whole.ModelBytes, feeds);
        var plan = Compiler.CompileSource(model, feeds, 0, null, ranks, default, batches,
            AttentionTests.Devices, null, tensorParallel: true, canReplicateInputs: true).ToArray();
        var branches = plan.Where(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node
            .Any(n => n.OpType is "Attention" or "MultiHeadAttention")).ToArray();
        Assert.Equal(ranks, branches.Length);
        Assert.All(branches, s => Assert.DoesNotContain(s.PredecessorIndices, id => branches.Any(b => b.Index == id)));
        Assert.Contains(plan, stage => branches.All(b => stage.PredecessorIndices.Contains(b.Index)));
        if (cache)
        {
            int owners = keys == 1 ? 1 : ranks;
            // Each cache has one owner per distinct key interval, even for MQA.
            Assert.Equal(owners * 2 + ranks * (scores ? 2 : 1), branches.Sum(stage => stage.OutputNames.Count));
        }
        if (format == AttentionFormat.Microsoft)
        {
            var biases = branches.SelectMany(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Initializer)
                .Where(t => t.DataType == 1 && t.Dims.Count == 1).ToArray();
            Assert.Equal(3 * ranks, biases.Length);
            Assert.Equal(Heads * (Width * 2 + valueWidth), biases.Sum(b => b.Dims[0]));
        }

        var rows = expected.Keys.ToDictionary(name => name, _ => new List<float>());
        for (int batch = 0; batch < batches; ++batch)
        {
            var sample = InferenceTensors.Slice(feeds, batch, batches, plan[0].SliceInputNames).ToArray();
            var split = Inference.Compare(whole.ModelBytes, plan, sample);
            foreach (var (name, tensor) in split) rows[name].AddRange(tensor.AsTensor<float>());
        }
        float worst = 0;
        foreach (var (name, value) in expected)
        {
            var baseline = value.AsTensor<float>().ToArray();
            var actual = direct[name].AsTensor<float>().ToArray();
            Assert.Equal(actual.Length, rows[name].Count);
            bool compressed = fixture.ExpandKeys && name is "present_key" or "present_value";
            int elements = fixture.Total * (name == "present_key" ? Width : valueWidth);
            int factor = compressed ? Heads / keys : 1;
            Assert.Equal(actual.Length * factor, baseline.Length);
            for (int i = 0; i < actual.Length; ++i)
            {
                float target = baseline[i / elements * factor * elements + i % elements];
                worst = Math.Max(worst, Math.Max(Math.Abs(target - actual[i]), Math.Abs(target - rows[name][i])));
            }
        }
        log.WriteLine($"{format} Q={Heads} KV={keys}, {ranks} ranks, {expected.Count} outputs, " +
            $"peak={plan.Max(s => s.EstimatedMemoryBytes)}, exchange={plan.Sum(s => s.TransferBytes)}, error={worst:G6}.");
        Assert.InRange(worst, 0, 1e-5f);
    }
}
