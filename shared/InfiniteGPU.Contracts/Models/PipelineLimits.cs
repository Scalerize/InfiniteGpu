using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Snapshot supplied by the server to the offline pipeline worker with each job.</summary>
public class PipelineRuntimeLimits
{
    [Range(1, 256)] public int MaxAudioMiB { get; set; } = 32;
    [Range(1, 4194304)] public int MaxWordBoxesBytes { get; set; } = 65536;
    [Range(1, 86400)] public int MaxAudioInputSeconds { get; set; } = 120;
    [Range(1, 86400)] public int MaxAudioOutputSeconds { get; set; } = 180;
    [Range(1, 384000)] public int MinSampleRateHz { get; set; } = 8000;
    [Range(1, 384000)] public int MaxSampleRateHz { get; set; } = 96000;
    [Range(1, 268435456)] public int MaxImagePixels { get; set; } = 16000000;
    [Range(1, 32768)] public int MaxImageSide { get; set; } = 1536;
    [Range(1, 65536)] public int MaxEmbeddingTokens { get; set; } = 512;
    [Range(1, 65536)] public int MaxQuestionTokens { get; set; } = 512;
    [Range(1, 65536)] public int MaxDocumentTokens { get; set; } = 512;
    [Range(1, 1024)] public int MaxDocumentWindows { get; set; } = 16;
    [Range(1, 32768)] public int MaxWordBoxes { get; set; } = 512;
    [Range(1, 65536)] public int MaxWordBytes { get; set; } = 128;
    [Range(1, 256)] public int MaxOutputMiB { get; set; } = 32;
}
