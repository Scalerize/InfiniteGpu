using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.FusedAttentionFixture;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class FusedAttentionTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void MissingCachePartnersRemainInternalToTheRank(bool initialize, bool keepKey)
    {
        var fixture = new FusedAttentionFixture(AttentionFormat.Explicit, Heads, AttentionMask.Broadcast,
            true, false, History: initialize ? 0 : 2);
        var (source, original) = fixture.Build();
        var expected = Inference.Run(source, original);
        var program = ModelProto.Parser.ParseFrom(source);
        var node = Assert.Single(program.Graph.Node);
        var inputs = original;
        if (initialize)
        {
            inputs = original[..^2];
            for (int i = 0; i < 2; i++)
            {
                program.Graph.Input.RemoveAt(program.Graph.Input.Count - 1);
                node.Input.RemoveAt(node.Input.Count - 1);
            }
        }
        else
        {
            while (node.Output.Count > (keepKey ? 2 : 1))
            {
                program.Graph.Output.RemoveAt(node.Output.Count - 1);
                node.Output.RemoveAt(node.Output.Count - 1);
            }
        }
        var adapted = program.ToByteArray();
        var canonical = Assert.Single(Compiler.CompileSource(adapted, inputs, 0, null,
            1, default, 1, AttentionTests.Devices, null));
        var direct = Inference.Run(canonical.ModelBytes, inputs);
        Assert.Equal(node.Output.ToArray(), canonical.OutputNames.ToArray());
        foreach (string output in node.Output)
            Assert.Equal(expected[output].AsTensor<float>().ToArray(), direct[output].AsTensor<float>().ToArray());
        var branches = Compiler.CompileSource(adapted, inputs, 0, null, 2, default, 1,
            AttentionTests.Devices, null, tensorParallel: true).ToArray();
        Assert.Equal(node.Output.ToArray(), branches[^1].OutputNames.ToArray());
        Inference.Compare(canonical.ModelBytes, branches, inputs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MemoryAdmissionCountsInternalScoresEvenWhenTheKernelDoesNotExposeThem(bool manual)
    {
        const int length = 4096, heads = 8, size = 32, ranks = 4;
        const long ceiling = 400L << 20;
        var model = Model("bounded");
        model.OpsetImport[0].Version = 23;
        string[] names = ["q", "k", "v"];
        foreach (var name in names) model.Graph.Input.Add(Tensor(name, 1, 1, heads, length, size));
        model.Graph.Node.Add(Op("Attention", names, "out"));
        model.Graph.Output.Add(Tensor("out", 1, 1, heads, length, size));
        var devices = Enumerable.Repeat(new StageCapacityDto(ceiling, 1L << 30), ranks).ToArray();
        var bytes = model.ToByteArray();
        Assert.Throws<InvalidOperationException>(() => Compiler.CompileSource(bytes, [], ceiling, null, 1, default,
            1, devices, null).ToArray());
        var stages = Compiler.CompileSource(bytes, [], ceiling, null, manual ? ranks : 0, default,
            1, devices, null, tensorParallel: manual).ToArray();
        Assert.Equal(ranks + 2, stages.Length);
        Assert.All(stages, stage => Assert.InRange(stage.EstimatedMemoryBytes, 1, ceiling));
        Assert.Equal(4L * length * heads * size * sizeof(float), stages.Sum(stage => stage.TransferBytes));
        Assert.All(stages[1..^1], stage =>
        {
            Assert.True(stage.EstimatedMemoryBytes >= 2L * length * length * (heads / ranks) * sizeof(float));
            Assert.Single(stage.OutputNames);
        });
    }

    [Theory]
    [InlineData(23)]
    [InlineData(24)]
    public void ARowMaskCannotBeMistakenForAHeadMaskByCoincidence(int opset)
    {
        var model = Model("coincidence");
        model.OpsetImport[0].Version = opset;
        var graph = model.Graph;
        var inputs = new List<NamedOnnxValue>();
        foreach (string name in new[] { "q", "k", "v" })
        {
            graph.Input.Add(Tensor(name, 1, "batch", Heads, Queries, Width));
            inputs.Add(Input(name, new float[Heads * Heads * Queries * Width], Heads, Heads, Queries, Width));
        }
        graph.Input.Add(Tensor("mask", 1, "batch", Queries, Queries));
        inputs.Add(Input("mask", new float[Heads * Queries * Queries], Heads, Queries, Queries));
        graph.Node.Add(Op("Attention", ["q", "k", "v", "mask"], "out"));
        graph.Output.Add(Tensor("out", 1, "batch", Heads, Queries, Width));
        var bytes = model.ToByteArray();
        var whole = Compiler.CompileSource(bytes, inputs, 0, null, 2, default, 1, AttentionTests.Devices, null,
            tensorParallel: true).ToArray();
        AssertStableFragments(whole);
        Inference.Compare(bytes, whole, inputs.ToArray());
        Assert.Throws<NotSupportedException>(() => Compiler.CompileSource(bytes, inputs, 0, null, 2, default, 3,
            AttentionTests.Devices, null, tensorParallel: true, canReplicateInputs: true).ToArray());
    }

    [Theory]
    [InlineData(23)]
    [InlineData(24)]
    public void SplittingHeadsPreservesKeyLengthSharedWithAnUnsplitMask(int opset)
    {
        var fixture = new FusedAttentionFixture(AttentionFormat.Explicit, Heads, AttentionMask.Broadcast, false, false);
        var (source, inputs) = fixture.Build();
        var model = ModelProto.Parser.ParseFrom(source);
        model.OpsetImport[0].Version = opset;
        foreach (var input in model.Graph.Input.Where(t => t.Name is "k" or "v" or "mask"))
            input.Type.TensorType.Shape.Dim[input.Name == "mask" ? 3 : 2].DimParam = "keys";
        var bytes = model.ToByteArray();
        var split = Compiler.CompileSource(bytes, inputs, 0, null, 2, default, 1, AttentionTests.Devices, null,
            tensorParallel: true).ToArray();
        AssertStableFragments(split);
        Inference.Compare(bytes, split, inputs);
    }

    private static void AssertStableFragments(IEnumerable<CompiledOnnxStage> stages)
    {
        foreach (var stage in stages)
        {
            var fragment = ModelProto.Parser.ParseFrom(stage.ModelBytes);
            Assert.Same(fragment, PortableKernels.Lower(fragment, default));
        }
    }

    [Fact]
    public void CacheIndirectionDoesNotAdmitIndependentRanksOrMicrobatches()
    {
        var fixture = new FusedAttentionFixture(AttentionFormat.Microsoft, Heads, AttentionMask.Broadcast, true, false);
        var (source, original) = fixture.Build();
        var program = ModelProto.Parser.ParseFrom(source);
        var op = Assert.Single(program.Graph.Node);
        op.Input.Add("");
        op.Input.Add("beam");
        program.Graph.Input.Add(Tensor("beam", 6, "batch", 1, fixture.Total));
        NamedOnnxValue[] inputs = [.. original, Input("beam", new int[Rows * fixture.Total], Rows, 1, fixture.Total)];
        foreach (int batches in new[] { 1, 3 })
            Assert.Throws<NotSupportedException>(() => Compiler.CompileSource(program.ToByteArray(), inputs, 0,
                null, 2, default, batches, AttentionTests.Devices, null, tensorParallel: true,
                canReplicateInputs: true).ToArray());
    }

    [Fact]
    public void ABandNeverOwnsHalfOfAKeyGroup()
    {
        var fixture = new FusedAttentionFixture(AttentionFormat.Flat, 2, AttentionMask.Broadcast, true, true);
        var (source, feeds) = fixture.Build();
        Assert.Throws<NotSupportedException>(() => Compiler.CompileSource(source, feeds, 0,
            null, 3, default, 1, AttentionTests.Devices, null, tensorParallel: true).ToArray());
        var plan = Compiler.CompileSource(source, feeds, 0, null, 2, default, 1,
            AttentionTests.Devices, null, tensorParallel: true).ToArray();
        Inference.Compare(source, plan, feeds);
        var fragments = plan.SelectMany(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph.Node)
            .Where(n => n.OpType == "Attention").ToArray();
        Assert.Equal(2, fragments.Length);
        Assert.All(fragments, n =>
        {
            Assert.Equal(3, n.Attribute.Single(a => a.Name == "q_num_heads").I);
            Assert.Equal(1, n.Attribute.Single(a => a.Name == "kv_num_heads").I);
        });
    }
}
