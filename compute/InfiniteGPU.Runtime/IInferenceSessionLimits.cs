namespace InfiniteGPU.Runtime;

/// <summary>Local quotas shared by the host and isolated session cache. No model or driver settings.</summary>
public interface IInferenceSessionLimits
{
    int MaxArtifactMiB { get; }
    int MaxInputMiB { get; }
    int MaxSessionModelMiB { get; }
    int SessionIdleSeconds { get; }
}
