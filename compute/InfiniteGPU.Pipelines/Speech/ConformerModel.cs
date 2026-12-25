using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class ConformerModel(StageContext stage, TransducerConfiguration config)
{
    internal PipelineReply Run()
    {
        var parameters = config.EncoderConfig;
        var filter = FilterSettings.Load(stage.Model, parameters.NumMelBins);
        int hop = parameters.SampleStep(filter.HopLength);
        var windows = SpeechWindows.Create(stage.Limits, filter.SamplingRate, hop, filter.HopLength);
        var encoder = new ConformerEncoder(stage, parameters);
        var features = stage.First ? new ConformerFeatures(stage.Weights, filter, parameters) : null;
        using var samples = stage.First ? WaveformSource.Open(stage, filter.SamplingRate, windows.MaximumSamples) : null;
        using var input = stage.First ? null : new ActivationStream(stage, false);
        using var output = stage.Last ? null : new ActivationStream(stage, true);
        var head = stage.Last && stage.Task == "automatic-speech-recognition" ? new SpeechTransducer(stage, config) : null;
        using var vectors = FeatureMatrixOutput.Open(stage, parameters.HiddenSize);
        for (long start = 0; samples != null ? start < samples.Length : !input!.End; start += windows.Step)
        {
            using var scope = NewDisposeScope();
            stage.Cancellation.ThrowIfCancellationRequested();
            Tensor x;
            int first, count;
            if (samples != null)
            {
                count = windows.Count(samples.Length, start);
                if (count == 0) break;
                var slice = samples.Read(windows, start, out first);
                x = features!.Embed(slice);
                if ((long)first + count > x.size(1)) throw new InvalidDataException("Incomplete conformer window.");
            }
            else
            {
                var scalar = ActivationLimit.Integers();
                var frame = input!.ReadBounded(ActivationLimit.Floats(3, windows.Frames + 1L, parameters.HiddenSize),
                    scalar, scalar);
                x = frame[0];
                first = frame[1].item<int>();
                count = frame[2].item<int>();
                if (x.dtype != ScalarType.Float32 || x.shape is not [1, var length, var width] ||
                    width != parameters.HiddenSize || length > windows.Frames + 1L ||
                    first < 0 || count < 1 || (long)first + count > length)
                    throw new InvalidDataException("Incompatible audio features.");
            }
            var encoded = encoder.Transform(x);
            if (output != null) output.Write(encoded, tensor(first), tensor(count));
            else
            {
                var valid = encoded.narrow(1, first, count);
                if (head != null) head.Consume(valid);
                else vectors!.Add(valid);
            }
        }
        if (!stage.Last) return new(Format: "igpa");
        return head?.Result() ?? vectors!.Complete();
    }
}
