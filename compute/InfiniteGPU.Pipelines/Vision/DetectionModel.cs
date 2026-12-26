using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record DetectionConfiguration
{
    public string ActivationFunction { get; init; } = "relu";
    public string PositionEmbeddingType { get; init; } = "sine";
    public bool Dilation { get; init; }
    public int EncoderLayers { get; init; }
    public int DecoderLayers { get; init; }
    public int EncoderAttentionHeads { get; init; }
    public int DecoderAttentionHeads { get; init; }
    [JsonPropertyName("id2label")] public Dictionary<int, string>? Labels { get; init; }
}

internal sealed class DetectionModel(StageContext stage, DetectionConfiguration config)
{
    private readonly int _groups = stage.Parameters.Partition is { } partition
        ? checked(partition.Stages.Sum(s => s.Count) - config.EncoderLayers - config.DecoderLayers - 2)
        : ResidualTopology.GroupCount(stage.Weights.Names);
    private int EncoderStart => _groups + 1;
    private readonly ModelWeights _weights = stage.Weights;
    private int DecoderStart => EncoderStart + config.EncoderLayers;

    public PipelineReply Run()
    {
        _weights.UseFilters(PipelineFamily.Detection);
        if (config.PositionEmbeddingType != "sine") throw new NotSupportedException("Unsupported DETR positions.");
        if (_groups <= 0) throw new InvalidDataException("Empty residual backbone.");
        var blocks = new ResidualBlocks(stage, ResidualTopology.Backbone, "relu", true);
        Tensor size, features;
        Tensor? position = null, queries = null, queryPosition = null;
        if (stage.First)
        {
            using var scope = NewDisposeScope();
            var processor = new ImageProcessor(stage);
            var pixels = processor.Load(800, keepRatio: true);
            size = tensor(new[] { processor.OriginalWidth, processor.OriginalHeight }).MoveToOuterDisposeScope();
            features = blocks.Stem(pixels).MoveToOuterDisposeScope();
        }
        else
        {
            using var input = new ActivationStream(stage, false);
            var tensors = input.Read(stage.Start <= EncoderStart ? 2 : stage.Start <= DecoderStart ? 3 : 5);
            input.ExpectEnd();
            size = tensors[0];
            features = tensors[1];
            if (tensors.Length > 2) position = tensors[2];
            if (tensors.Length > 3) (queries, queryPosition) = (tensors[3], tensors[4]);
        }

        for (int i = 0; i < _groups; i++)
        {
            if (!stage.Runs(i + 1)) continue;
            var group = ResidualTopology.ReadGroup(_weights.Names, i);
            bool dilated = i == _groups - 1 && config.Dilation;
            features = blocks.Group(features, i, group.Depth, group.Bottleneck,
                i > 0 && !dilated, dilation: dilated ? 2 : 1);
        }
        if (stage.Runs(EncoderStart))
        {
            using var scope = NewDisposeScope();
            var projected = _weights.Convolve(features, "model.input_projection", [1, 1], [0, 0], hasBias: true);
            features.Dispose();
            position = Positions(projected).MoveToOuterDisposeScope();
            features = projected.flatten(2).transpose(1, 2).MoveToOuterDisposeScope();
        }

        for (int i = 0; i < config.EncoderLayers; i++)
        {
            if (!stage.Runs(i + EncoderStart)) continue;
            var next = Layer(features, position!, $"model.encoder.layers.{i}", config.EncoderAttentionHeads);
            features.Dispose();
            features = next;
        }
        if (stage.Runs(DecoderStart))
        {
            queryPosition = _weights["model.query_position_embeddings.weight"].unsqueeze(0);
            queries = zeros_like(queryPosition);
        }
        for (int i = 0; i < config.DecoderLayers; i++)
        {
            if (!stage.Runs(i + DecoderStart)) continue;
            var next = Layer(queries!, queryPosition!, $"model.decoder.layers.{i}", config.DecoderAttentionHeads,
                features, position);
            queries!.Dispose();
            queries = next;
        }
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            if (queries is not null) output.Write(size, features, position!, queries, queryPosition!);
            else if (position is not null) output.Write(size, features, position);
            else output.Write(size, features);
            return new(Format: "igpa");
        }
        return Head(queries!, size);
    }

    private static Tensor Positions(Tensor x)
    {
        using var scope = NewDisposeScope();
        int half = checked((int)x.size(1)) / 2;
        long h = x.size(2), w = x.size(3);
        if (half % 2 != 0) throw new InvalidDataException("Invalid sine embedding width.");
        var inverse = tensor(Enumerable.Range(0, half / 2)
            .Select(i => MathF.Pow(10000f, -2f * i / half)).ToArray());
        Tensor Axis(long length)
        {
            var phase = (arange(1, length + 1, dtype: ScalarType.Float32) / (length + 1e-6) * Math.Tau)
                .unsqueeze(-1) * inverse;
            return stack([phase.sin(), phase.cos()], -1).flatten(1);
        }
        var y = Axis(h).unsqueeze(1).expand(h, w, half);
        var z = Axis(w).unsqueeze(0).expand(h, w, half);
        return cat([y, z], -1).view(1, h * w, half * 2).MoveToOuterDisposeScope();
    }

    private Tensor Attention(Tensor query, Tensor key, Tensor value, string root, int heads)
    {
        using var scope = NewDisposeScope();
        var result = Neural.Attention(_weights.Linear(query, root + ".q_proj"), _weights.Linear(key, root + ".k_proj"),
            _weights.Linear(value, root + ".v_proj"), heads);
        return _weights.Linear(result, root + ".out_proj").MoveToOuterDisposeScope();
    }

    private Tensor Layer(Tensor x, Tensor position, string layer, int heads, Tensor? context = null, Tensor? spatial = null)
    {
        stage.Cancellation.ThrowIfCancellationRequested();
        using var scope = NewDisposeScope();
        var key = x + position;
        var state = _weights.Norm(x + Attention(key, key, x, layer + ".self_attn", heads),
            layer + ".self_attn_layer_norm", 1e-5);
        if (context is not null)
        {
            var cross = Attention(state + position, context + spatial!, context, layer + ".encoder_attn", heads);
            state = _weights.Norm(state + cross, layer + ".encoder_attn_layer_norm", 1e-5);
        }
        var mid = Neural.Activate(_weights.Linear(state, layer + ".fc1"), config.ActivationFunction);
        return _weights.Norm(state + _weights.Linear(mid, layer + ".fc2"), layer + ".final_layer_norm", 1e-5)
            .MoveToOuterDisposeScope();
    }

    private PipelineReply Head(Tensor queries, Tensor size)
    {
        if (size.dtype != ScalarType.Int32 || size.numel() != 2) throw new InvalidDataException("Invalid image dimensions.");
        int w = size[0].item<int>(), h = size[1].item<int>();
        if (w < 1 || h < 1 || (long)w * h > stage.Limits.MaxImagePixels) throw new InvalidDataException("Invalid image size.");
        var hidden = _weights.Norm(queries, "model.decoder.layernorm", 1e-5);
        var (logits, boxes) = DetectionHead.Predict(_weights, hidden, classLayers: 0, boxLayers: 3);
        return DetectionHead.Report(stage, config.Labels, w, h, logits, boxes);
    }
}
