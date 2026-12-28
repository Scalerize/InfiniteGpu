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

    internal ModelFixture(bool tied, int vocabulary = 47, bool adjacent = false, int layers = 4, bool absolute = false,
        SelectiveStateGeometry? state = null, bool normalized = false, int hidden = 24, bool adaptive = false,
        bool gated = false, bool hybrid = false)
    {
        Config = new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = layers, HiddenSize = hidden, IntermediateSize = 32,
            NumAttentionHeads = 3, NumKeyValueHeads = 1, MaxPositionEmbeddings = 1024, VocabSize = vocabulary,
            TieWordEmbeddings = tied
        };
        if (absolute)
            Config = Config with
            {
                ModelType = "gpt2", NumKeyValueHeads = Config.NumAttentionHeads,
                AttentionBias = true, MlpBias = true, Absolute = new("stack.", "gelu_new")
            };
        if (normalized)
            Config = Config with
            {
                ModelType = ResidualNormalization.Implementation, HiddenAct = "gelu", SlidingWindow = 5,
                LayerTypes = Enumerable.Range(0, layers).Select(i =>
                    i % 2 == 0 ? "full_attention" : "sliding_attention").ToArray(),
                Residuals = new(true, "gelu", 1.75, .85, 2048, null, true, 5, 6)
            };
        if (adaptive)
            Config = Config with
            {
                OriginalMaxPositionEmbeddings = 4, PartialRotaryFactor = .75,
                RopeScaling = System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    type = "longrope", short_factor = new double[] { 1, 1.1, 1.2 }, long_factor = new double[] { 1.5, 2, 2.1 }
                })
            };
        if (state != null)
            Config = Config with
            {
                ModelType = SelectiveStateGeometry.Implementation, NumAttentionHeads = 0, NumKeyValueHeads = 0,
                HeadDim = 0, StateSpace = state
            };
        if (gated)
        {
            const ProjectionStorage f = ProjectionStorage.Float;
            var layer = new GatedLayerStorage(f, f, f, f, f, f, f, f);
            var text = new GatedTextGeometry(2, 64, 128, 4, 2, 16, 48, 128, 5,
                ["full_attention", "sliding_attention"], [10000, 20000], 1e-5, 1e-5, 1, 1, 1,
                "silu", false, false, 1, null);
            Config = Config with
            {
                ModelType = GatedDecoderGeometry.Implementation, NumHiddenLayers = text.NumHiddenLayers,
                HiddenSize = text.HiddenSize, IntermediateSize = text.IntermediateSize, NumAttentionHeads = text.NumAttentionHeads,
                NumKeyValueHeads = text.NumKeyValueHeads, VocabSize = text.VocabSize, MaxPositionEmbeddings = text.MaxPositionEmbeddings,
                LayerTypes = text.LayerTypes, SlidingWindow = text.SlidingWindow, RmsNormEps = text.RmsNormEps,
                Gated = text, ProjectionStorage = new(f, f, [layer, layer], "F32")
            };
        }
        if (hybrid)
        {
            const string prefix = "model.language_model.";
            var geometry = new HybridGeometry(hidden, Config.IntermediateSize, 3, 1, 6, Config.MaxPositionEmbeddings,
                "cs", 3, 5, 1e-5, 10000, 5000, 1, 1, true, true, true, false, 1) { ChannelsLast = tied };
            int count = Enumerable.Range(0, geometry.Layers).Sum(i =>
                WeightLayout.HybridBlock(geometry, prefix + $"layers.{i}.", i).Count());
            string codes = new((char)('A' + (int)ProjectionStorage.Float), count + (tied ? 2 : 3));
            var text = new HybridTextGeometry(geometry, prefix, prefix + (tied ? "embed_tokens.weight" : "lm_head.weight"),
                vocabulary, codes);
            Config = Config with
            {
                ModelType = HybridTextGeometry.Implementation, NumHiddenLayers = geometry.Layers,
                NumAttentionHeads = geometry.Heads, NumKeyValueHeads = geometry.KeyValueHeads, HeadDim = geometry.HeadWidth,
                SlidingWindow = geometry.Window, RmsNormEps = geometry.Epsilon, RopeTheta = geometry.Theta, Hybrid = text
            };
        }
        var rng = new Random(836);
        using var stream = File.OpenWrite(_file);
        using var writer = new BinaryWriter(stream);
        var all = WeightLayout.ForStage(Config.Shape, new LayerRange(0, Config.NumHiddenLayers), tied).ToArray();
        if (adjacent)
            Config = Config with { Storage = new(Enumerable.Repeat((byte)GgmlType.F32, all.Length).ToArray(), true) };
        foreach (var shape in all)
        {
            _slices.Add(shape.Name, new WeightSlice(shape.Name, _file, stream.Position,
                shape.Elements * sizeof(float), "F32", shape.Dimensions));
            if (adjacent && (shape.Name.EndsWith(".q_proj.weight", StringComparison.Ordinal) ||
                shape.Name.EndsWith(".k_proj.weight", StringComparison.Ordinal)))
            {
                int dim = Config.Shape.HeadWidth, width = Config.HiddenSize;
                var values = new float[shape.Elements];
                for (int i = 0; i < values.Length; i++) values[i] = (rng.NextSingle() - .5f) * .32f;
                for (int row = 0; row < shape.Dimensions[0]; row++)
                {
                    int from = row / dim * dim + row % dim / 2 + row % 2 * (dim / 2);
                    for (int col = 0; col < width; col++) writer.Write(values[from * width + col]);
                }
            }
            else
                for (var i = 0; i < shape.Elements; i++)
                    writer.Write(shape.Dimensions.Length == 1 ? 1f : (rng.NextSingle() - .5f) * .32f);
        }
        if (state != null) Config = Config.BindWeights(_slices.Values);
        if (gated) Config = DecoderConfig.FromGated(Config.Gated!, _slices.Values);
    }

    public WeightSlice Resolve(string name) => _slices[name];

    internal string Fingerprint()
    {
        using var source = File.OpenRead(_file);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(source));
    }

    internal (DecoderPipeline Pipeline, StageProbe[] Stages, PipelineProbe Probe) Open(int count, int window,
        bool projectFirst, bool inferenceOnly = false, int chunk = 16, bool stream = false, bool checkpoint = false,
        string? checkpointPattern = null)
    {
        var job = new Workload(Math.Max(64, chunk), chunk, window, 4,
            ReturnToEmbedding: projectFirst, InferenceOnly: inferenceOnly)
            { StreamWeights = stream, CheckpointActivations = checkpoint, CheckpointPattern = checkpointPattern };
        return Open(count, job);
    }

    internal (DecoderPipeline Pipeline, StageProbe[] Stages, PipelineProbe Probe) Open(int count, Workload job,
        string? scratchDirectory = null, int initialVersion = 0)
    {
        var probe = new PipelineProbe();
        var stages = new StageProbe[count];
        for (var i = 0; i < count; ++i)
        {
            var start = Config.NumHiddenLayers * i / count;
            var end = Config.NumHiddenLayers * (i + 1) / count;
            var definition = new StageDefinition(Config, job, new LayerRange(start, end - start));
            stages[i] = new StageProbe(new DecoderStage(definition, this, 256L << 20,
                scratchDirectory: scratchDirectory), probe);
        }
        return (new DecoderPipeline(stages, initialVersion), stages, probe);
    }

    public void Dispose() => File.Delete(_file);
}
