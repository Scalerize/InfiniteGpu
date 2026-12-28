namespace InfiniteGPU.Contracts.Models;

/// <summary>Wire types accepted for a decoder's compressed input. These methods can only
/// restrict a submitted file. The worker verifies the graph again for every placement.</summary>
public static class OnnxImageInput
{
    public static bool IsVector(string? type, long[]? shape) => type == "uint8" &&
        shape is [-1 or > 0 and <= int.MaxValue];

    public static bool IsImageFile(string extension) => extension is "png" or "apng" or "jpg" or "jpeg" or
        "webp" or "bmp" or "tif" or "tiff" or "jp2" or "j2k" or "jpc" or "pbm" or "pgm" or "pnm" or "ppm" or "pxm";

    public static bool IsAccepted(string extension) => extension is "npy" or "npz" or "json" || IsImageFile(extension);
}
