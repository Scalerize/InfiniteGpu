using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Image inference settings embedded in a timm checkpoint. Training-only
/// augmentation and alternate evaluation resolutions do not enter the worker plan.</summary>
internal sealed record TimmPreprocessing
{
    internal static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public int[]? InputSize { get; init; }
    public string? Interpolation { get; init; }
    public string? CropMode { get; init; }
    public double CropPct { get; init; } = 1;
    public float[]? Mean { get; init; }
    public float[]? Std { get; init; }
    public int? NumClasses { get; init; }

    internal int Filter => Interpolation switch
    {
        "nearest" => 0, "bilinear" => 2, "bicubic" or null => 3,
        _ => throw new NotSupportedException("The selected resize filter is unavailable.")
    };

    internal void Validate()
    {
        if (InputSize is not [3, > 0, > 0] || CropMode is not (null or "center" or "squash") ||
            !(CropPct is > 0 and <= 1) || Mean is not { Length: 3 } || Std is not { Length: 3 } ||
            !Mean.All(float.IsFinite) || !Std.All(v => float.IsFinite(v) && v > 0))
            throw new NotSupportedException("The image checkpoint is missing compatible input dimensions or normalization settings.");
    }
}
