using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.Backend.Features.Templates.Application;

/// <summary>Use inspected uploads to narrow the worker's duration and resampling bounds.</summary>
internal static class AudioAdmission
{
    internal static WaveformBudget Estimate(PipelineNetwork model, BoundInputs inputs, PipelineLimits policy, int window) =>
        Estimate(model, inputs.MaxBinaryBytes, policy, window);

    internal static WaveformBudget Estimate(PipelineNetwork model, long bytes, PipelineLimits policy, int window) =>
        WaveformBudget.Estimate(bytes, model.SampleRate, policy.MaxAudioInputSeconds,
            policy.MinSampleRateHz, policy.MaxSampleRateHz, policy.AudioSampleLimit, window, policy.CompressedAudioFrames);

    internal static void ValidateLanguage(PipelineNetwork? model, BoundInputs inputs)
    {
        foreach (var item in inputs.Items)
            if (item.TryGetValue("language", out var value) && SpeechLanguages.Index(model?.SpeechLanguages, value) < 0)
                throw new AdmissionException(422, "Choose a language code supported by this speech checkpoint.");
    }

    internal static PipelineLimits Measure(PipelineNetwork? model, WaveHeader[] sources, PipelineLimits policy)
    {
        if (sources.Length == 0) return policy;
        int maximum = 0;
        int rate = model?.Hybrid is { Listening: true } hybrid ? hybrid.Model.SampleRate : model?.SampleRate ?? 0;
        if (rate > 0 && (rate < policy.MinSampleRateHz || rate > policy.MaxSampleRateHz))
            throw new AdmissionException(422, "The model's audio sample rate is outside the configured range.");
        // The same limits also guard PCM synthesis. Preserve its permitted output rates.
        bool known = rate > 0 && model?.Family != PipelineFamily.Vits && model?.Hybrid?.Speaking != true;
        bool measured = rate > 0;
        int samples = 0;
        int low = rate, high = rate;
        foreach (var wave in sources)
        {
            // A large metadata chunk can put the data header beyond the permitted probe.
            // Retain the original limit for that batch. Still validate the other known files.
            if (wave == default)
            {
                maximum = policy.MaxAudioInputSeconds;
                known = false;
                measured = false;
                continue;
            }
            if (wave.SampleRate < policy.MinSampleRateHz || wave.SampleRate > policy.MaxSampleRateHz)
                throw new AdmissionException(422, "The audio sample rate is outside the configured range.");
            if (wave.Frames > (long)wave.SampleRate * policy.MaxAudioInputSeconds)
                throw new AdmissionException(422, "The recording exceeds the configured input duration.");
            long projected = rate > 0 ? WaveformBudget.Resampled(wave.Frames, wave.SampleRate, rate) : 0;
            if (projected > Array.MaxLength)
                throw new AdmissionException(422, "This recording exceeds the encoder sample range at the requested rate.");
            if (wave.Frames == 0) measured = false;
            samples = Math.Max(samples, (int)projected);
            if (model?.CodecEncoder is { Channels: > 1 } encoder && wave.Channels != 1 && wave.Channels != encoder.Channels)
                throw new AdmissionException(422, "Choose mono audio or the number of channels expected by this model.");
            if (model?.Hybrid is { Listening: true, Model.Audio: { } audio } path)
            {
                var filter = path.Model;
                int context = WaveformBudget.ContextSamples(audio.Positions, filter.Stride, filter.Fourier, filter.Hop);
                if (projected > context)
                    throw new AdmissionException(422, "This recording is longer than the model's audio context.");
            }
            // Compare exact frames to the original policy first. Round upward only for the job snapshot.
            maximum = wave.Frames == 0 ? policy.MaxAudioInputSeconds : Math.Max(maximum, 1 + (wave.Frames - 1) / wave.SampleRate);
            low = Math.Min(low, wave.SampleRate);
            high = Math.Max(high, wave.SampleRate);
        }
        return policy with
        {
            MaxAudioInputSeconds = maximum,
            MinSampleRateHz = known ? low : policy.MinSampleRateHz,
            MaxSampleRateHz = known ? high : policy.MaxSampleRateHz,
            InputAudioSamples = measured ? samples : 0
        };
    }
}
