using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record WaveformConfiguration
{
    public required string ModelType { get; init; }
    public required int HiddenSize { get; init; }
    public int? IntermediateSize { get; init; }
    public required int NumHiddenLayers { get; init; }
    public required int NumAttentionHeads { get; init; }
    public int[] ConvStride { get; init; } = [];
    public int[] ConvKernel { get; init; } = [];
    public string HiddenAct { get; init; } = "gelu";
    public string FeatExtractActivation { get; init; } = "gelu";
    public string FeatExtractNorm { get; init; } = "group";
    public double LayerNormEps { get; init; } = 1e-5;
    public bool DoStableLayerNorm { get; init; }
    public int NumConvPosEmbeddingGroups { get; init; } = 16;
    public bool UseWeightedLayerSum { get; init; }
    public WaveformGeometry? Waveform { get; init; }
    public string? ProblemType { get; init; }
    public bool AddAdapter { get; init; }
    public int? PadTokenId { get; init; }
    [JsonPropertyName("id2label")] public Dictionary<int, string>? Labels { get; init; }
}

internal sealed record WaveformProcessor
{
    public int SamplingRate { get; init; } = WaveformBudget.SpeechRate;
    public bool DoNormalize { get; init; } = true;
    public int? FeatureSize { get; init; }
    public int? NumMelBins { get; init; }
    internal int Bands => NumMelBins ?? FeatureSize ?? WaveformConformer.DefaultBands;
    public int Stride { get; init; } = WaveformConformer.DefaultStride;
    public bool DoNormalizePerMelBins { get; init; } = true;

    internal static Tensor Standardize(Tensor audio)
    {
        using var scope = NewDisposeScope();
        var (variance, mean) = audio.var_mean(false);
        return ((audio - mean) / (variance + 1e-7).sqrt()).MoveToOuterDisposeScope();
    }
}

internal sealed class WaveformEncoder(StageContext stage, WaveformConfiguration config)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly string _root = config.Waveform?.Prefix ??
        (stage.Weights.Names.Any(n => n.StartsWith(config.ModelType + ".", StringComparison.Ordinal)) ? config.ModelType + "." : "");

    internal PipelineReply Run()
    {
        if (config.AddAdapter) throw new NotSupportedException("This waveform encoder has an additional adapter.");
        var processor = Configuration.ReadOrDefault<WaveformProcessor>(stage.Model, "preprocessor_config.json");
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        var layout = config.Waveform?.Conformer;
        int hop, receptive;
        if (layout is { Channels: > 0 })
        {
            hop = layout.Hop(processor.Bands, processor.Stride, processor.FeatureSize ?? processor.Bands);
            receptive = WaveformConformer.Receptive(hop);
        }
        else (hop, receptive) = SpeechWindow.Convolutions(config.ConvStride, config.ConvKernel);
        var windows = SpeechWindows.Create(stage.Limits, processor.SamplingRate, hop, receptive);
        int window = windows.Frames, step = windows.Step;
        using var samples = stage.First ? WaveformSource.Open(stage, processor.SamplingRate, windows.MaximumSamples) : null;
        var mel = stage.First && layout is { Channels: > 0 } ? new StackedMelFeatures(processor) : null;
        using var head = new WaveformHead(stage, config.HiddenSize, config.Labels, config.PadTokenId ?? 0,
            multiLabel: config.ProblemType == "multi_label_classification");
        using var mix = stage.Task == "audio-classification" && (config.Waveform?.Weighted ?? config.UseWeightedLayerSum)
            ? _weights["layer_weights"].softmax(0) : null;
        for (long start = 0; samples != null ? start < samples.Length : !source!.End; start += step)
        {
            using var scope = NewDisposeScope();
            stage.Cancellation.ThrowIfCancellationRequested();
            Tensor x;
            Tensor? sum;
            int first, count;
            if (samples != null)
            {
                count = windows.Count(samples.Length, start);
                if (count == 0) break;
                var slice = samples.Read(windows, start, out first);
                var input = new float[Math.Max(slice.Length, receptive)];
                slice.CopyTo(input);
                x = Features(tensor(input), processor.DoNormalize, mel);
                if ((long)first + count > x.size(1)) throw new InvalidDataException("Incomplete waveform window.");
                sum = mix is null ? null : x * mix[0];
            }
            else
            {
                var features = ActivationLimit.Floats(3, window + 1L, config.HiddenSize);
                var scalar = ActivationLimit.Integers();
                var state = mix is null ? source!.ReadBounded(features, scalar, scalar)
                    : source!.ReadBounded(features, scalar, scalar, features);
                x = state[0];
                first = state[1].item<int>();
                count = state[2].item<int>();
                sum = mix is null ? null : state[3];
                if (x.ndim != 3 || x.size(0) != 1 || x.size(2) != config.HiddenSize || first < 0 ||
                    count < 1 || (long)first + count > x.size(1) || x.size(1) > window + 1 ||
                    sum is not null && !sum.shape.SequenceEqual(x.shape))
                    throw new InvalidDataException("Invalid waveform activation.");
            }
            Tensor? positions = null;
            var conformer = layout != null && stage.End > 1 && stage.Start <= config.NumHiddenLayers
                ? new ConformerLayer(stage, x, config.HiddenSize, config.NumAttentionHeads,
                    config.HiddenAct, _root, layout, config.LayerNormEps) : null;
            for (int i = 0; i < config.NumHiddenLayers; i++)
            {
                if (!stage.Runs(i + 1)) continue;
                stage.Cancellation.ThrowIfCancellationRequested();
                if (config.Waveform is { Buckets: > 0 } geometry)
                    positions ??= GatedPositionBias.Distances(_weights, geometry, checked((int)x.size(1)));
                var next = conformer?.Transform(x, i) ?? Layer(x, i, positions);
                x.Dispose();
                x = next;
                if (sum is not null)
                {
                    using var contribution = x * mix![i + 1];
                    sum.add_(contribution);
                }
            }
            if (sink != null)
            {
                if (sum is null) sink.Write(x, tensor(first), tensor(count));
                else sink.Write(x, tensor(first), tensor(count), sum);
            }
            else
            {
                if (config.Waveform?.Stable ?? config.DoStableLayerNorm)
                {
                    var normalized = _weights.Norm(x, _root + "encoder.layer_norm", config.LayerNormEps);
                    if (sum is not null) sum.add_((normalized - x) * mix![config.NumHiddenLayers]);
                    x = normalized;
                }
                head.Add((sum ?? x).narrow(1, first, count));
            }
        }
        return stage.Last ? head.Complete() : new(Format: "igpa");
    }

    private Tensor Convolutions(Tensor audio, bool normalize)
    {
        using var scope = NewDisposeScope();
        if (normalize) audio = WaveformProcessor.Standardize(audio);
        var x = audio.view(1, 1, -1);
        for (int i = 0; i < config.ConvStride.Length; i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            var prefix = _root + $"feature_extractor.conv_layers.{i}.";
            var y = nn.functional.conv1d(x, _weights[prefix + "conv.weight"], _weights.Optional(prefix + "conv.bias"),
                stride: config.ConvStride[i]);
            if (config.FeatExtractNorm == "group" && i == 0)
                y = nn.functional.group_norm(y, y.size(1), _weights[prefix + "layer_norm.weight"], _weights[prefix + "layer_norm.bias"]);
            if (config.FeatExtractNorm == "layer")
                y = _weights.Norm(y.transpose(1, 2), prefix + "layer_norm", 1e-5).transpose(1, 2);
            x.Dispose();
            x = Neural.Activate(y, config.FeatExtractActivation).MoveToOuterDisposeScope();
        }
        return x.transpose(1, 2).MoveToOuterDisposeScope();
    }

    private Tensor Features(Tensor audio, bool normalize, StackedMelFeatures? mel)
    {
        using var scope = NewDisposeScope();
        var x = mel?.Transform(audio) ?? Convolutions(audio, normalize);
        if (_weights.Has(_root + "feature_projection.layer_norm.weight"))
            x = _weights.Norm(x, _root + "feature_projection.layer_norm", config.LayerNormEps);
        if (_weights.Has(_root + "feature_projection.projection.weight"))
            x = _weights.Linear(x, _root + "feature_projection.projection");
        if (config.Waveform?.Conformer != null) return x.MoveToOuterDisposeScope();
        string path = _root + "encoder.pos_conv_embed.conv";
        var kernel = _weights.Optional(path + ".weight") ?? _weights.Cached(path + ".normalized", () =>
        {
            var vector = _weights.Optional(path + ".weight_v") ?? _weights[path + ".parametrizations.weight.original1"];
            var scale = _weights.Optional(path + ".weight_g") ?? _weights[path + ".parametrizations.weight.original0"];
            return vector * (scale / vector.square().sum([0, 1], true).sqrt());
        });
        var positions = nn.functional.conv1d(x.transpose(1, 2), kernel, _weights.Optional(path + ".bias"),
            padding: kernel.size(2) / 2, groups: config.NumConvPosEmbeddingGroups);
        x = x + Neural.Activate(positions.narrow(2, 0, x.size(1)), config.FeatExtractActivation).transpose(1, 2);
        if (!config.DoStableLayerNorm) x = _weights.Norm(x, _root + "encoder.layer_norm", config.LayerNormEps);
        return x.MoveToOuterDisposeScope();
    }

    private Tensor Layer(Tensor x, int layer, Tensor? positions)
    {
        using var scope = NewDisposeScope();
        var prefix = _root + $"encoder.layers.{layer}.";
        var attention = Attention(x, prefix, positions, config.NumAttentionHeads, int.MaxValue);
        x = Merge(x, attention, prefix + "layer_norm");
        return Merge(x, FeedForward(x, prefix), prefix + "final_layer_norm").MoveToOuterDisposeScope();
    }

    private Tensor Merge(Tensor x, Tensor update, string norm)
    {
        var result = x + update;
        return config.DoStableLayerNorm ? result : _weights.Norm(result, norm, config.LayerNormEps);
    }

    private Tensor Attention(Tensor x, string prefix, Tensor? positions, int heads, int maximum)
    {
        using var scope = NewDisposeScope();
        var y = config.DoStableLayerNorm ? _weights.Norm(x, prefix + "layer_norm", config.LayerNormEps) : x;
        string attention = prefix + "attention.";
        var (q, k, v) = _weights.Triple(y, attention + "q_proj", attention + "k_proj", attention + "v_proj");
        int tile = Math.Min(maximum, WaveformGeometry.QueryRows(checked((int)y.size(1)), heads));
        if (positions is not null && stage.Section is { } part)
        {
            // WavLM gates each head using the corresponding, unprojected hidden channels.
            int width = config.HiddenSize / config.NumAttentionHeads;
            y = y.narrow(2, (long)part.First * width, (long)part.Count * width);
        }
        var attended = Neural.AttentionRows(q, k, v, heads, tile, stage.Cancellation,
            positions is null ? null : GatedPositionBias.ForLayer(_weights, attention, y, positions));
        return _weights.Linear(attended, prefix + "attention.out_proj").MoveToOuterDisposeScope();
    }

    private Tensor FeedForward(Tensor x, string prefix)
    {
        var y = config.DoStableLayerNorm ? _weights.Norm(x, prefix + "final_layer_norm", config.LayerNormEps) : x;
        var wide = Neural.Activate(_weights.Linear(y, prefix + "feed_forward.intermediate_dense"), config.HiddenAct);
        return _weights.Linear(wide, prefix + "feed_forward.output_dense");
    }

    internal PipelineReply RunSection()
    {
        if (config.AddAdapter || config.Waveform is not { Conformer: null } waveform)
            throw new InvalidDataException("This waveform encoder requires an intact block.");
        var part = stage.Section!;
        string prefix = _root + $"encoder.layers.{stage.Start - 1}.";
        string norm = prefix + (part.Attention ? "layer_norm" : "final_layer_norm");
        var processor = Configuration.ReadOrDefault<WaveformProcessor>(stage.Model, "preprocessor_config.json");
        var (hop, receptive) = SpeechWindow.Convolutions(config.ConvStride, config.ConvKernel);
        int positions = checked(SpeechWindows.Create(stage.Limits, processor.SamplingRate, hop, receptive).Frames + 1);
        bool weighted = stage.Task == "audio-classification" && waveform.Weighted;
        using var mix = weighted && !part.Attention && part.Ends ? _weights["layer_weights"].softmax(0) : null;
        var scalar = ActivationLimit.Integers();
        var state = ActivationLimit.Floats(3, positions, config.HiddenSize);
        return TensorSectionRunner.Run(stage, config.NumHiddenLayers, config.HiddenSize, positions,
            config.NumAttentionHeads, config.IntermediateSize ?? checked(config.HiddenSize * 4),
            Project,
            (x, update) => Merge(x, update, norm), weighted ? [scalar, scalar, state] : [scalar, scalar],
            Validate, mix is null ? null : frame => frame[3].add_(frame[0] * mix[stage.Start]));

        Tensor Project(Tensor x)
        {
            if (!part.Attention) return FeedForward(x, prefix);
            var distances = waveform.Buckets == 0 ? null :
                GatedPositionBias.Distances(_weights, waveform, checked((int)x.size(1)));
            return Attention(x, prefix, distances, part.Count, stage.Limits.PrefillChunkTokens);
        }

        void Validate(Tensor[] frame)
        {
            int first = frame[1].item<int>(), count = frame[2].item<int>();
            if (first < 0 || count < 1 || (long)first + count > frame[0].size(1) ||
                weighted && !frame[3].shape.AsSpan().SequenceEqual(frame[0].shape))
                throw new InvalidDataException("Invalid waveform activation.");
        }
    }
}
