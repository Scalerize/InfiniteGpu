using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Pipelines.Speech;

internal static class SpeechWindows
{
    internal static SpeechWindow Create(PipelineRuntimeLimits limits, int sampleRate, int hop, int? receptive = null) =>
        SpeechWindow.Create(limits.SpeechEncoderWindowSeconds, limits.SpeechEncoderOverlapMs, sampleRate, hop, receptive);
}
