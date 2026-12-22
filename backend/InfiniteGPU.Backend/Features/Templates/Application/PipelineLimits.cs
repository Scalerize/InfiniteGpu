using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed class PipelineLimits : PipelineRuntimeLimits
{
    [Range(1, 4194304)] public int MaxTextBytes { get; set; } = 65536;
    [Range(1, 4194304)] public int MaxPromptBytes { get; set; } = 65536;
    [Range(1, 4194304)] public int MaxTextToAudioBytes { get; set; } = 2000;
    [Range(1, 4194304)] public int MaxQuestionBytes { get; set; } = 2048;
    [Range(1, 4194304)] public int MaxLabelsBytes { get; set; } = 4096;
    [Range(1, 4096)] public int MaxLabels { get; set; } = 64;
    [Range(1, 65536)] public int MaxLabelCharacters { get; set; } = 100;
    [Range(1, 256)] public int MaxImageMiB { get; set; } = 16;
    [Range(1, 1024)] public int MaxItems { get; set; } = 128;
    [Range(1, 8192)] public int MaxNewTokens { get; set; } = 8192;

    // Reapply current policy to previously published signatures as well as new requests.
    public ModelField Apply(string? pipeline, ModelField field) => field with
    {
        MaxBytes = field.Name switch
        {
            "text" when pipeline == "text-to-audio" => MaxTextToAudioBytes,
            "text" or "context" or "other" => MaxTextBytes,
            "prompt" => MaxPromptBytes,
            "question" => MaxQuestionBytes,
            "labels" => MaxLabelsBytes,
            "word_boxes" => MaxWordBoxesBytes,
            "image" => (long)MaxImageMiB << 20,
            "audio" => (long)MaxAudioMiB << 20,
            _ => field.MaxBytes
        }
    };
}
