using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record SpectrogramSettings
{
    public int SamplingRate { get; init; } = WaveformBudget.SpeechRate;
    public float Mean { get; init; } = -4.2677393f;
    public float Std { get; init; } = 4.5689974f;
    public bool DoNormalize { get; init; } = true;
}

internal sealed class SpectrogramTransformer(StageContext stage, VisionConfiguration config)
{
    internal PipelineReply Run()
    {
        var settings = Configuration.ReadOrDefault<SpectrogramSettings>(stage.Model, "preprocessor_config.json");
        string? prefix = config.SpectrogramPrefix ?? (stage.Last ? NormalizationPrefix() : null);
        var tower = new VisionTransformer(stage, config, prefix);
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        int rate = settings.SamplingRate;
        var grid = new SpectrogramGeometry(config.MaxLength, config.NumMelBins);
        var limits = grid.Window(rate);
        var (hop, length, fftSize, span) = limits;
        if (!float.IsFinite(settings.Std) || settings.Std <= 0 || !float.IsFinite(settings.Mean))
            throw new InvalidDataException("Invalid AST preprocessing.");
        int rows = grid.Positions(config.PatchSize, config.FrequencyStride, config.TimeStride);
        using var samples = stage.First ? WaveformSource.Open(stage, rate, limits.MaximumSamples) : null;
        var filters = stage.First ? MelFeatures.FilterBank(config.NumMelBins, fftSize / 2 + 1, rate, 20, rate / 2d,
            slaney: false, normalized: false, triangularMel: true) : null;
        using var window = stage.First ? hann_window(length, periodic: false) : null;
        double[]? logits = null;
        using var features = FeatureMatrixOutput.Open(stage, config.HiddenSize);
        int frames = 0;
        for (long offset = 0; samples != null ? offset < samples.Length : !source!.End; offset += span)
        {
            using var scope = NewDisposeScope();
            stage.Cancellation.ThrowIfCancellationRequested();
            Tensor x;
            int count;
            if (samples != null)
            {
                int actual = Math.Min(limits.MaximumSamples, samples.Length - (int)offset);
                var data = new float[Math.Max(length, actual)];
                samples.Read((int)offset, actual).CopyTo(data);
                var spectra = Features(tensor(data), window!, filters!, length, hop, fftSize, settings, out count);
                x = tower.Embed(spectra, [config.FrequencyStride, config.TimeStride]);
            }
            else
            {
                var state = source!.ReadBounded(ActivationLimit.Floats(3, rows, config.HiddenSize), ActivationLimit.Integers());
                x = state[0];
                count = state[1].item<int>();
                if (x.ndim != 3 || x.size(0) != 1 || x.size(1) != rows || x.size(2) != config.HiddenSize ||
                    count < 1 || count > config.MaxLength)
                    throw new InvalidDataException("Invalid AST activation.");
            }
            for (int i = 0; i < config.NumHiddenLayers; i++)
            {
                if (!stage.Runs(i + 1)) continue;
                stage.Cancellation.ThrowIfCancellationRequested();
                var next = tower.Block(x, i);
                x.Dispose();
                x = next;
            }
            if (sink != null)
            {
                sink.Write(x, tensor(count));
                continue;
            }
            x = stage.Weights.Norm(x, prefix + "layernorm", config.LayerNormEps);
            var pooled = (x.select(1, 0) + x.select(1, 1)) * 0.5;
            if (stage.Task == "audio-feature-extraction")
            {
                features!.Add(pooled);
                continue;
            }
            var output = stage.Weights.Linear(stage.Weights.Norm(pooled, "classifier.layernorm", config.LayerNormEps),
                "classifier.dense");
            var values = Neural.Floats(output);
            logits ??= new double[values.Length];
            for (int i = 0; i < values.Length; i++) logits[i] += count * values[i];
            frames = checked(frames + count);
        }
        if (!stage.Last) return new(Format: "igpa");
        if (features != null) return features.Complete();
        if (logits == null || frames == 0) throw new InvalidDataException("No acoustic frames.");
        return AudioScores.Top(tensor(logits.Select(v => (float)(v / frames)).ToArray()), config.Labels,
            config.ProblemType == "multi_label_classification");
    }

    private string? NormalizationPrefix()
    {
        const string suffix = "layernorm.weight";
        foreach (var name in stage.Weights.Names)
            if (name.EndsWith(suffix, StringComparison.Ordinal) && name != "classifier.layernorm.weight")
                return name[..^suffix.Length];
        return null;
    }

    private Tensor Features(Tensor data, Tensor window, Tensor filters, int length, int hop, int size,
        SpectrogramSettings settings, out int count)
    {
        // Kaldi-style frames. DC removal and pre-emphasis operate on each frame before the non-periodic Hann.
        using var scope = NewDisposeScope();
        var mel = KaldiFeatures.LogMel(data, window, filters, length, hop, size);
        count = checked((int)mel.size(1));
        var padded = zeros(config.NumMelBins, config.MaxLength);
        padded.narrow(1, 0, count).copy_(mel);
        if (settings.DoNormalize) padded.sub_(settings.Mean).div_(2 * settings.Std);
        return padded.unsqueeze(0).unsqueeze(0).MoveToOuterDisposeScope();
    }
}
