using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record TemporalEmbeddingConfiguration(TemporalEmbeddingGeometry TemporalEmbedding, TemporalFilter Filter);

/// <summary>One independent vector for each encoder window. No label matching or identity prediction.</summary>
internal sealed class TemporalEmbeddingModel(StageContext stage, TemporalEmbeddingConfiguration config)
{
    private readonly TemporalEmbeddingGeometry _shape = config.TemporalEmbedding;
    private readonly TemporalLayers _layers = new(stage.Weights, config.TemporalEmbedding, config.Filter);

    internal PipelineReply Run()
    {
        var windows = SpeechWindows.Create(stage.Limits, _shape.SampleRate, _shape.Hop);
        using var source = stage.First ? WaveformSource.Open(stage, _shape.SampleRate, windows.MaximumSamples) : null;
        return Process(source, windows);
    }

    internal PipelineReply Process(float[]? samples)
    {
        using var source = samples == null ? null : new WaveformSource(samples);
        return Process(source, SpeechWindows.Create(stage.Limits, _shape.SampleRate, _shape.Hop));
    }

    private PipelineReply Process(WaveformSource? samples, SpeechWindow windows)
    {
        if (stage.First != (samples != null) || stage.Last != stage.Runs(_shape.End - 1) ||
            config.Filter.Filters.Length != _shape.Layers || config.Filter.Dilations.Length != _shape.Layers ||
            config.Filter.ProjectionWidths.Length != _shape.Embeddings)
            throw new InvalidDataException("Invalid temporal embedding stage.");
        bool normalize = stage.First &&
            Configuration.ReadOrDefault<WaveformProcessor>(stage.Model, "preprocessor_config.json").DoNormalize;
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        using var results = FeatureMatrixOutput.Open(stage, _shape.Output);
        for (long offset = 0; samples != null ? offset < samples.Length : !source!.End; offset += windows.Step)
        {
            using var scope = NewDisposeScope();
            stage.Cancellation.ThrowIfCancellationRequested();
            Tensor x;
            int first = 0, count = 0;
            if (samples != null)
            {
                var slice = samples.Read(windows, offset, out first);
                x = _layers.Features(slice, normalize);
                count = offset + windows.Step >= samples.Length
                    ? slice.Length / _shape.Hop + 1 - first : windows.Step / _shape.Hop;
            }
            else if (stage.Start <= _shape.Pool)
                (x, first, count) = ReadChannels(source!, windows);
            else
                x = ReadProjection(source!);

            for (int i = Math.Max(0, stage.Start - 1); i < Math.Min(_shape.Layers, stage.End - 1); i++)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                var next = _layers.Layer(x, i);
                x.Dispose();
                x = next;
            }
            if (stage.End <= _shape.Pool)
            {
                sink!.Write(x, tensor(new int[] { first, count }));
                continue;
            }
            if (stage.Runs(_shape.Pool))
                x = _layers.Pool(x.narrow(2, first, count));
            for (int i = 0; i < _shape.Embeddings; ++i)
                if (stage.Runs(_shape.FirstEmbedding + i)) x = _layers.Project(x, i);
            if (sink != null) sink.Write(x);
            else
            {
                if (!x.shape.AsSpan().SequenceEqual([1L, _shape.Output]) || !isfinite(x).all().item<bool>())
                    throw new InvalidDataException("Invalid temporal embedding.");
                results!.Add(x);
            }
        }
        if (!stage.Last) return new(Format: "igpa");
        return results!.Complete();
    }

    private (Tensor Features, int First, int Count) ReadChannels(ActivationStream input, SpeechWindow windows)
    {
        int width = config.Filter.WidthAfter(_shape, stage.Start - 1);
        var bound = ActivationLimit.Floats(3, Math.Max(windows.Frames + 1L, _shape.MinimumFrames), width);
        var pair = input.ReadBounded(bound, ActivationLimit.Integers(2));
        var features = pair[0];
        if (features.shape is not [1, var channels, var frames] || channels != width ||
            frames < _shape.MinimumFrames || pair[1].shape is not [2])
            throw new InvalidDataException("Invalid temporal input channels.");
        int first = pair[1][0].item<int>(), count = pair[1][1].item<int>();
        if (first < 0 || count < 1 || (long)first + count > frames)
            throw new InvalidDataException("Invalid temporal context.");
        return (features, first, count);
    }

    private Tensor ReadProjection(ActivationStream input)
    {
        int expected = config.Filter.WidthAfter(_shape, stage.Start - 1);
        var value = input.ReadBounded(ActivationLimit.Floats(2, 1, expected))[0];
        if (value.dtype != ScalarType.Float32 || !value.shape.AsSpan().SequenceEqual([1L, expected]))
            throw new InvalidDataException("Invalid temporal projection.");
        return value;
    }
}
