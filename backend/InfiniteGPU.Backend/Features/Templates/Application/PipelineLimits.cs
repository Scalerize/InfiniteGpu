using System.ComponentModel.DataAnnotations;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record PipelineLimits : PipelineRuntimeLimits
{
    [Range(1, int.MaxValue)] public int AutoSpeechWorkers { get; set; } = 8;
    [Range(1, int.MaxValue)] public int SpeechWindowsPerWorker { get; set; } = 2;
    [Range(1, int.MaxValue)] public int RuntimeMiB { get; set; } = 256;
    [Range(0, int.MaxValue)] public int AllocationMarginPercent { get; set; } = 15;
    [Range(0, int.MaxValue)] public int VocabularyExpansion { get; set; } = 16;
    [Range(0, int.MaxValue)] public int SpeechPreprocessingMiB { get; set; } = 64;
    // Set to zero to plan images, video and recordings against the worst case without probing headers.
    [Range(0, 2048)] public int MediaProbeKiB { get; set; } = 16;
    // The catalog can coalesce small reads in legacy torch.save files. Workers never prefetch.
    [Range(0, int.MaxValue >> 10)] public int LegacyProbeKiB { get; set; } = 64;
    [Range(0, int.MaxValue)] public int VideoCodecMiB { get; set; } = 384;
    [Range(1, int.MaxValue)] public int MaxStages { get; set; } = 256;
    // Limits search work, never the number of layers. Zero keeps the greedy feasible plan.
    [Range(0, int.MaxValue)] public int WindowSearchSteps { get; set; } = DevicePlanner.DefaultWindowSearchSteps;
    [Range(1, int.MaxValue)] public int MaxStageRuns { get; set; } = 4096;
    [Range(1, 4194304)] public int MaxTextBytes { get; set; } = 65536;
    [Range(1, 4194304)] public int MaxPromptBytes { get; set; } = 65536;
    [Range(1, 4194304)] public int MaxTextToAudioBytes { get; set; } = 4194304;
    [Range(1, 4194304)] public int MaxQuestionBytes { get; set; } = 2048;
    [Range(1, 4194304)] public int MaxLabelsBytes { get; set; } = 4096;
    [Range(1, 4096)] public int MaxLabels { get; set; } = 64;
    [Range(1, 65536)] public int MaxLabelCharacters { get; set; } = 100;
    [Range(1, 256)] public int MaxImageMiB { get; set; } = 16;
    [Range(1, 1024)] public int MaxItems { get; set; } = 128;
    [Range(1, 8192)] public int MaxNewTokens { get; set; } = 8192;

    internal Compute.Hub.HubReadPolicy HubPolicy => new(MaxHeaderMiB << 20, MaxMetadataMiB << 20, MaxHubFiles,
        PinnedComponents) { LegacyProbeBytes = LegacyProbeKiB << 10 };

    // Reapply current policy to previously published signatures as well as new requests.
    public ModelField Apply(string? pipeline, ModelField field) => field with
    {
        MaxBytes = field.Name switch
        {
            "text" when pipeline == "text-to-audio" => MaxTextToAudioBytes,
            "text" or "context" or "other" => MaxTextBytes,
            "prompt" or "language" => MaxPromptBytes,
            "question" => MaxQuestionBytes,
            "labels" => MaxLabelsBytes,
            "word_boxes" => MaxWordBoxesBytes,
            "image" => (long)MaxImageMiB << 20,
            "audio" => (long)MaxAudioMiB << 20,
            "video" => (long)MaxVideoMiB << 20,
            _ => field.MaxBytes
        }
    };
}
