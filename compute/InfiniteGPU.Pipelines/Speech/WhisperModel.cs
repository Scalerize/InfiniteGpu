using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class WhisperModel(StageContext stage, SequenceConfiguration config)
{
    internal PipelineReply Run()
    {
        stage.Weights.UseFilters(PipelineFamily.SpeechEncoder);
        bool transcribe = stage.Task == "automatic-speech-recognition";
        bool classify = stage.Task == "audio-classification";
        string prefix = config.SpeechEncoder?.Prefix ?? config.Prefix;
        var settings = Configuration.ReadOrDefault<AcousticSettings>(stage.Model, "preprocessor_config.json");
        var generation = transcribe && stage.Last ? SpeechGeneration.Read(stage, config) : null;
        var model = new SequenceTransformer(stage, config with { Prefix = prefix });
        using var head = !transcribe && stage.Last
            ? new WaveformHead(stage, config.Width, config.Labels,
                multiLabel: config.ProblemType == "multi_label_classification", pooledFeatures: true) : null;
        using var tokenizer = generation != null ? new CheckpointTokenizer(stage.Model, stage.Directory) : null;
        using var input = stage.First ? null : new ActivationStream(stage, false);
        using var output = stage.Last ? null : new ActivationStream(stage, true);
        using var mix = classify && config.SpeechEncoder?.Weighted == true ? stage.Weights["layer_weights"].softmax(0) : null;
        int frames = checked(config.MaxSourcePositions * 2);
        int step = checked(frames * settings.HopLength);
        if (step <= 0 || stage.Last != stage.Runs(config.EncoderLayers + 1))
            throw new InvalidDataException("Invalid speech encoder layout.");
        using var samples = stage.First ? WaveformSource.Open(stage, settings.SamplingRate, step) : null;
        var transcript = new List<string>();
        for (long first = 0; samples != null ? first < samples.Length : !input!.End; first += step)
        {
            using var scope = NewDisposeScope();
            stage.Cancellation.ThrowIfCancellationRequested();
            Tensor tokens;
            Tensor? sum;
            if (samples != null)
            {
                var clip = samples.Read((int)first, Math.Min(step, samples.Length - (int)first));
                tokens = Embed(clip, frames, settings, prefix + "encoder.");
                sum = mix is null ? null : zeros_like(tokens);
            }
            else
            {
                var bound = ActivationLimit.Floats(3, config.MaxSourcePositions, config.Width);
                var state = mix is null ? input!.ReadBounded(bound) : input!.ReadBounded(bound, bound);
                tokens = state[0];
                sum = mix is null ? null : state[1];
                if (!Valid(tokens) || sum is not null && !Valid(sum))
                    throw new InvalidDataException("Invalid speech encoder state.");
            }

            // Accumulate pre-layer states as they pass the assigned blocks. The last state uses
            // the encoder's output normalization, even when that norm belongs to another worker.
            void Accumulate(int layer, Tensor hidden) => sum!.add_(hidden * mix![layer]);
            var encoded = model.Encode(tokens, 1, sum is null ? null : Accumulate, stage.Limits.PrefillChunkTokens);
            if (output != null)
            {
                if (sum is null) output.Write(encoded);
                else output.Write(encoded, sum);
            }
            else if (head != null)
            {
                if (sum is not null) Accumulate(config.EncoderLayers, encoded);
                head.Add(sum ?? encoded);
            }
            else
            {
                var tokensOut = model.Generate(encoded, generation!.Settings, stage.Parameters.Pipeline.MaxNewTokens, generation.Prefix);
                transcript.Add(tokenizer!.Decode(tokensOut).Trim());
            }
        }
        input?.ExpectEnd();
        if (!stage.Last) return new(Format: "igpa");
        return head?.Complete() ?? new PipelineReply(Text: string.Join(' ', transcript).Trim());
    }

    private bool Valid(Tensor state) => state.dtype == ScalarType.Float32 &&
        state.shape.AsSpan().SequenceEqual([1L, config.MaxSourcePositions, config.Width]);

    private Tensor Embed(ReadOnlySpan<float> samples, int frames, AcousticSettings settings, string prefix)
    {
        using var scope = NewDisposeScope();
        var mel = MelFeatures.Whisper(samples, 0, frames, config.NumMelBins, settings);
        var x = Convolve(mel, prefix + "conv1", 1);
        x = Convolve(x, prefix + "conv2", 2);
        return stage.Weights.AddPositions(x.transpose(1, 2), prefix + "embed_positions.weight").MoveToOuterDisposeScope();
    }

    private Tensor Convolve(Tensor x, string prefix, int stride) =>
        stage.Weights.Convolve(x, prefix, [stride], [1], hasBias: true).gelu();
}
