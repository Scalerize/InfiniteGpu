using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class SelectiveStateTests
{
    private const string Root = "imported.body.";
    private const int Width = 256, Channels = 640, Layers = 7;

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    public void TheTensorLayoutDefinesTheRecurrenceAndItsPhysicalCost(bool tied, bool bias, bool convBias)
    {
        var tensors = Checkpoint(tied, bias, convBias);
        var binding = TensorSchema.Bind(Description(), tensors);
        Assert.True(binding.Program.Supports("text-generation"));
        Assert.Equal(PipelineFamily.Causal, binding.Network.Family);
        Assert.Equal(0, binding.Network.BlockFor(Root + "embeddings.weight"));
        Assert.Equal(3, binding.Network.BlockFor(Root + "layers.2.mixer.conv1d.weight"));
        Assert.Equal(binding.Network.Blocks - 1, binding.Network.BlockFor(Root + "norm_f.weight"));

        var shape = Assert.IsType<DecoderConfig>(binding.Decoder).Shape;
        Assert.Equal(new SelectiveStateGeometry(Root, 9, 5, 3, bias, convBias, true), shape.StateSpace);
        Assert.Equal(0, shape.Heads);
        Assert.Equal(int.MaxValue, shape.Context);
        Assert.Equal(tied, shape.Tied);
        Assert.Equal(tensors.Sum(t => t.Length), PipelinePlanner.ModelBytes(shape, 4));
        var job = new Workload(2048, 32, ReturnToEmbedding: tied);
        var ranges = new LayerRange[] { new(0, 3), new(3, 1), new(4, 3) };
        Assert.Equal(tensors.Sum(t => t.Length), ranges.Sum(r => PipelinePlanner.StoredBytes(shape, job, r)));
        Assert.Equal(shape.BlockElements,
            WeightLayout.Enumerate(shape, new(1, 1), false).Sum(t => t.Elements));
        var (input, output) = AdapterLayout.Layer(shape, 2);
        Assert.Equal(new AdapterTarget(Root + "layers.2.mixer.in_proj", Width, 2 * Channels), input);
        Assert.Equal(new AdapterTarget(Root + "layers.2.mixer.out_proj", Channels, Width), output);
        Assert.Equal(8L * (input.Input + input.Output + output.Input + output.Output) * Layers,
            AdapterLayout.Elements(shape, new(0, Layers), 8));
    }

    [Fact]
    public void TheWorkerHoldsOneStatePerLayerEvenForLongInputs()
    {
        var shape = TensorSchema.Bind(Description(), Checkpoint()).Decoder!.Shape;
        var job = new Workload(2048, 32, Frames: 3, ReturnToEmbedding: true) { StreamWeights = true };
        var longJob = job with { ContextTokens = 1_000_000 };
        var layers = new LayerRange(1, 4);
        Assert.Equal(Channels * (9L + 2) * sizeof(float), shape.StateSpace!.RecurrentBytes(Channels, 4));
        Assert.Equal(PipelinePlanner.EstimateBytes(shape, job, layers), PipelinePlanner.EstimateBytes(shape, longJob, layers));
        Assert.Equal(0, PipelinePlanner.AttentionFileBytes(shape, longJob, layers));
        WorkerOffer[] offers = [new("small", 384L << 20, 10e9, 40e6, .001),
            new("large", 640L << 20, 24e9, 100e6, .002)];
        var stages = PipelinePlanner.Plan(shape, job, offers, 2).Stages;
        Assert.Equal(2, stages.Count);
        Assert.Equal(Layers, stages.Sum(s => s.Layers.Count));
        Assert.Equal(2, stages.Select(s => s.Worker).Distinct().Count());
    }

    [Fact]
    public void MissingDescriptionsAdditionalOperatorsAndInconsistentLayersFailBeforeScheduling()
    {
        var tensors = Checkpoint();
        var description = Description();
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(new { }), tensors));
        Assert.Throws<InvalidDataException>(() => TensorSchema.Bind(Description(Layers + 1), tensors));
        Assert.Throws<InvalidDataException>(() => TensorSchema.Bind(Description(states: 11), tensors));
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(Description(bidirectional: true), tensors));
        var index = tensors.FindIndex(t => t.Name == Root + "layers.3.mixer.dt_proj.bias");
        var extra = tensors[index] with { Name = Root + "layers.3.mixer.second_dt.bias" };
        tensors.Add(extra);
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(description, tensors));
        tensors.RemoveAt(index);
        Assert.Throws<NotSupportedException>(() => TensorSchema.Bind(description, tensors));
    }

    private static JsonElement Description(int count = Layers, int states = 9, bool bidirectional = false) =>
        JsonSerializer.SerializeToElement(new
        {
            model_type = "unpublished_experiment",
            d_model = Width, n_layer = count, state_size = states, time_step_rank = "auto", bidirectional
        });

    private static List<WeightSlice> Checkpoint(bool tied = true, bool bias = false, bool convBias = true)
    {
        var shape = new TransformerShape(Layers, Width, Channels, 0, 0, 0, 8192, int.MaxValue, tied, false,
            10000, 1e-5) { StateSpace = new(Root, 9, 5, 3, bias, convBias, true) };
        var tensors = new List<WeightSlice>();
        long offset = 0;
        foreach (var t in WeightLayout.ForStage(shape, new(0, Layers), false))
        {
            bool dense = t.Dimensions.Length == 2 && !shape.IsStaticTable(t.Name);
            long length = t.Elements * (dense ? 2 : 4);
            tensors.Add(new(t.Name, "archive", offset, length, dense ? "BF16" : "F32", t.Dimensions));
            offset += length;
        }
        return tensors;
    }
}
