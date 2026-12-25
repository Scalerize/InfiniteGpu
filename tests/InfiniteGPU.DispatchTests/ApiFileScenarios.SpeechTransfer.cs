#if DISPATCH_REAL_PIPELINES
using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private static void CheckSpeechTransfer(PipelineNetwork model, byte[] input, ExecutionRequestedDto work,
            CompletedStage[] results)
        {
            var parameters = Present(JsonSerializer.Deserialize<PipelineParameters>(work.Subtask.ParametersJson, JsonSerializerOptions.Web));
            var policy = Present(parameters.Pipeline.Limits);
            if (policy.InputAudioSamples == 0) return; // A short probe or absent STREAMINFO count kept the policy bound.
            var status = FlacHeader.Recognized(input) ? FlacHeader.Probe(input, input.Length, out var wave)
                : WaveHeader.Probe(input, input.Length, out wave);
            Require(status == AudioProbeResult.Complete && wave.Frames > 0 &&
                policy.InputAudioSamples == WaveformBudget.Resampled(wave.Frames, wave.SampleRate, model.SampleRate));
            var partition = parameters.Partition;
            if (partition == null || partition.Index == partition.Stages.Length - 1) return;
            var stage = partition.Stages[partition.Index];
            var sizes = SpeechTransfers.Measure(model, policy.InputAudioSamples, policy.SpeechEncoderWindowSeconds,
                policy.SpeechEncoderOverlapMs, partition.MaxWindows);
            if (sizes == null) return;
            long actual = results.Sum(r => r.Response.Windows?.Sum(bytes => bytes.LongLength) ??
                Present(r.Response.Binary).LongLength);
            Require(sizes[stage.First + stage.Count - 1] == actual);
            Console.WriteLine($"PASS {policy.InputAudioSamples} samples, stage {partition.Index + 1}, " +
                $"{results.Length} worker(s), exact reservation {actual} B.");
        }
    }
}
#endif
