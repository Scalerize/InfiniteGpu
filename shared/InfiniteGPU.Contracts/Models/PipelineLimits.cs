using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Snapshot supplied by the server to the offline pipeline worker with each job.</summary>
public record PipelineRuntimeLimits
{
    public Dictionary<string, string> PinnedComponents { get; set; } = new(StringComparer.Ordinal);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PipelineAdapter? Adapter { get; init; }

    [Range(1, int.MaxValue)] public int MaxParallelWindows { get; set; } = 8;
    [Range(0, int.MaxValue)] public int MatrixWorkspaceMiB { get; set; } = 128;
    [Range(0, 1)] public double MatrixRelativeTolerance { get; set; } = 1e-5;

    // Transport and file limits are distinct from the inference working set.
    [Range(1, 2047)] public int MaxHeaderMiB { get; set; } = 32;
    [Range(1, 2047)] public int MaxMetadataMiB { get; set; } = 192;
    [Range(1, int.MaxValue)] public int MaxHubFiles { get; set; } = 8192;
    [Range(1, 2047)] public int MaxActivationMiB { get; set; } = 256;
    [Range(1, 2047)] public int MaxRequestMiB { get; set; } = 64;
    [Range(1, int.MaxValue)] public int SpeechEncoderWindowSeconds { get; set; } = 30;
    [Range(0, int.MaxValue)] public int SpeechEncoderOverlapMs { get; set; } = 800;
    [Range(1, int.MaxValue)] public int SpeechFrameTile { get; set; } = 384;
    [Range(1, int.MaxValue)] public int SpeechWindowCharacters { get; set; } = 192;
    [Range(1, 2047)] public int MaxVideoMiB { get; set; } = 256;
    [Range(1, int.MaxValue)] public int DiffusionSteps { get; set; } = 20;
    [Range(0, double.MaxValue)] public double DiffusionGuidance { get; set; } = 5;
    public long? DiffusionSeed { get; set; }
    [Range(0, 1)] public double DiffusionImageStrength { get; set; } = 0.8;
    [Range(0, int.MaxValue)] public int DiffusionMotionBucket { get; set; } = 127;
    [Range(0, double.MaxValue)] public double DiffusionVideoNoise { get; set; } = 0.02;
    // Zero retains the mesh sampling resolution specified by the checkpoint.
    [Range(0, int.MaxValue)] public int MeshResolution { get; set; }
    [Range(1, int.MaxValue)] public int DiffusionImageWidth { get; set; } = 512;
    [Range(1, int.MaxValue)] public int DiffusionImageHeight { get; set; } = 512;
    [Range(1, int.MaxValue)] public int DiffusionVideoWidth { get; set; } = 256;
    [Range(1, int.MaxValue)] public int DiffusionVideoHeight { get; set; } = 256;
    [Range(1, int.MaxValue)] public int DiffusionVideoFrames { get; set; } = 17;
    public const int DefaultFramesPerSecond = 8;
    [Range(1, int.MaxValue)] public int DiffusionFramesPerSecond { get; set; } = DefaultFramesPerSecond;
    [Range(1, int.MaxValue)] public int DiffusionTextLength { get; set; } = 512;
    [Range(0, 1)] public double DetectionScoreThreshold { get; set; } = 0.5;
    [Range(1, int.MaxValue)] public int PrefillChunkTokens { get; set; } = 256;
    [Range(1, int.MaxValue)] public int VideoFramesPerPrompt { get; set; } = 8;
    [Range(1, int.MaxValue)] public int MaxVideoFrames { get; set; } = 54000;
    [Range(1, 2047)] public int MaxAudioMiB { get; set; } = 32;
    [Range(1, 4194304)] public int MaxWordBoxesBytes { get; set; } = 65536;
    [Range(1, int.MaxValue)] public int MaxAudioInputSeconds { get; set; } = 120;
    [Range(1, int.MaxValue)] public int MaxAudioOutputSeconds { get; set; } = 180;
    [Range(1, 384000)] public int MinSampleRateHz { get; set; } = 8000;
    [Range(1, 384000)] public int MaxSampleRateHz { get; set; } = 96000;
    /// <summary>Source frames per channel reserved for compressed recordings. Zero for PCM-only jobs.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int CompressedAudioFrames { get; init; }
    /// <summary>Longest inspected input after resampling. Zero keeps the uninspected duration bound.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int InputAudioSamples { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int AudioSampleLimit => InputAudioSamples > 0 ? Math.Min(InputAudioSamples, Array.MaxLength) : Array.MaxLength;
    [Range(1, int.MaxValue)] public int DepthInputPixels { get; set; } = 524288;
    // Source and processed dimensions may differ. The former can be tightened by the server
    // using the inspected upload, without altering the processor's resize or crop behavior.
    public int InputPixels { get; init; }
    /// <summary>Per-group patch rows derived from the inspected source dimensions. Zero uses processor bounds.</summary>
    public int InputGridRows { get; init; }
    /// <summary>Maximum groups and cumulative patch rows for a single inspected tiled image.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int InputGridGroups { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long InputGridTotalRows { get; init; }
    /// <summary>Prompt positions reserved for projected media and its control tokens at admission.
    /// Missing on older assignments, whose original reservation must remain valid.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MediaPromptTokens { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int SourcePixels => InputPixels > 0 ? Math.Min(MaxImagePixels, InputPixels) : MaxImagePixels;
    [Range(1, 268435456)] public int MaxImagePixels { get; set; } = 16000000;
    [Range(1, 32768)] public int MaxImageSide { get; set; } = 1536;
    [Range(1, 65536)] public int MaxEmbeddingTokens { get; set; } = 512;
    [Range(1, 65536)] public int MaxQuestionTokens { get; set; } = 512;
    [Range(1, 65536)] public int MaxDocumentTokens { get; set; } = 512;
    [Range(1, 1024)] public int MaxDocumentWindows { get; set; } = 16;
    [Range(1, 32768)] public int MaxWordBoxes { get; set; } = 512;
    [Range(1, 65536)] public int MaxWordBytes { get; set; } = 128;
    [Range(1, 2047)] public int MaxOutputMiB { get; set; } = 32;
}
