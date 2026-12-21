using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.LoraTests;

/// <summary>A deterministic, tiny dense decoder. TorchSharp executes real causal attention and LoRA gradients.</summary>
internal sealed class ModelFixture : IWeights, IDisposable
{
    internal DecoderConfig Config { get; }
    private readonly Dictionary<string, WeightSlice> _slices = new(StringComparer.Ordinal);
    private readonly string _file = Path.GetTempFileName();

    internal ModelFixture(bool tied)
    {
        Config = new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 4, HiddenSize = 24, IntermediateSize = 32,
            NumAttentionHeads = 3, NumKeyValueHeads = 1, MaxPositionEmbeddings = 1024, VocabSize = 47,
            TieWordEmbeddings = tied
        };
        var rng = new Random(836);
        using var stream = File.OpenWrite(_file);
        using var writer = new BinaryWriter(stream);
        foreach (var shape in WeightLayout.ForStage(Config.Shape, new LayerRange(0, Config.NumHiddenLayers), tied))
        {
            _slices.Add(shape.Name, new WeightSlice(shape.Name, _file, stream.Position,
                shape.Elements * sizeof(float), "F32", shape.Dimensions));
            for (var i = 0; i < shape.Elements; i++)
                writer.Write(shape.Dimensions.Length == 1 ? 1f : (rng.NextSingle() - .5f) * .32f);
        }
    }

    public WeightSlice Resolve(string name) => _slices[name];

    internal (DecoderPipeline Pipeline, StageProbe[] Stages, PipelineProbe Probe) Open(int count, int window,
        bool projectFirst, bool inferenceOnly = false, int chunk = 16)
    {
        var job = new Workload(Math.Max(64, chunk), chunk, window, 4,
            ReturnToEmbedding: projectFirst, InferenceOnly: inferenceOnly);
        var probe = new PipelineProbe();
        var stages = new StageProbe[count];
        for (var i = 0; i < count; ++i)
        {
            var start = Config.NumHiddenLayers * i / count;
            var end = Config.NumHiddenLayers * (i + 1) / count;
            var definition = new StageDefinition(Config, job, new LayerRange(start, end - start));
            stages[i] = new StageProbe(new DecoderStage(definition, this, 256L << 20), probe);
        }
        return (new DecoderPipeline(stages), stages, probe);
    }

    public void Dispose() => File.Delete(_file);
}
