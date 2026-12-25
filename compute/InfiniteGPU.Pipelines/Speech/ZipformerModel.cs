using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record ZipformerConfiguration(ZipformerGeometry Zipformer, JsonElement TextConfig)
{
    internal int Language(StageContext stage)
    {
        if (!stage.Parameters.Inputs.TryGetValue("language", out var value)) return 0;
        int language = SpeechLanguages.Index(Zipformer.Languages, value);
        if (language < 0) throw new InvalidDataException("The selected checkpoint does not contain this language.");
        return language;
    }
}

internal sealed class ZipformerModel(StageContext stage, ZipformerConfiguration configuration)
{
    internal PipelineReply Run()
    {
        var model = configuration.Zipformer;
        var windows = SpeechWindows.Create(stage.Limits, ZipformerGeometry.SampleRate, model.Hop, ZipformerGeometry.Receptive);
        int language = stage.First ? configuration.Language(stage) : 0;
        var front = stage.First ? new ZipformerFeatures(stage, model, language) : null;
        using var samples = stage.First ? WaveformSource.Open(stage, ZipformerGeometry.SampleRate, windows.MaximumSamples) : null;
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        var decoder = stage.Last && stage.Task == "automatic-speech-recognition" ?
            new ZipformerDecoder(stage, configuration) : null;
        using var vectors = FeatureMatrixOutput.Open(stage, model.Width);
        for (long offset = 0; samples != null ? offset < samples.Length : !source!.End; offset += windows.Step)
        {
            using var scope = NewDisposeScope();
            stage.Cancellation.ThrowIfCancellationRequested();
            var encoder = new ZipformerEncoder(stage, model);
            if (samples != null)
            {
                int count = windows.Count(samples.Length, offset);
                if (count == 0) break;
                var clip = samples.Read(windows, offset, out int first);
                encoder.Start(front!, language, clip, first, count);
            }
            else encoder.Read(source!, windows);
            encoder.Transform();
            if (sink != null) encoder.Write(sink);
            else if (decoder != null) decoder.Consume(encoder.Valid(), encoder.Language);
            else vectors!.Add(encoder.Valid());
        }
        if (!stage.Last) return new(Format: "igpa");
        return decoder?.Result() ?? vectors!.Complete();
    }
}
