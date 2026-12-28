using System.Text.Json.Serialization;

namespace InfiniteGPU.Contracts.Models;

/// <summary>TimeSpan ticks of a verified synthetic dense projection, including the readback.
/// Cold includes uploading a fresh matrix. Neither a model name nor a device identifier is sent.</summary>
public readonly record struct ProjectionTiming(long Cpu, long Cold, long Warm)
{
    [JsonIgnore]
    public bool Valid => Cpu is > 0 and <= TimeSpan.TicksPerMinute &&
        Cold is > 0 and <= TimeSpan.TicksPerMinute && Warm is > 0 and <= TimeSpan.TicksPerMinute;

    // Warm already includes conversions, transfers, dispatch and synchronous readback.
    // Charge only the observed first-use increment across the planned matrix uses.
    public long SetupTicks(int reuse) => Math.Max(0, Cold - Warm) / Math.Max(1, reuse);
}

/// <summary>One fixed synthetic probe size from a native decoder. These values only affect estimated
/// projection time, never accelerator permissions, resource minima or the cost of a training step.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProjectionTimingsDto(int WeightBytes, int Width, int Rows,
    ProjectionTiming Forward, ProjectionTiming? Backward, ProjectionTiming Single)
{
    // Probe and rank the same synthetic shapes. An irregular native dimension is never
    // transmitted. Decode (up to three rows) and tiled forward use different shaders.
    public static int ProbeWidth(int width) => width switch
    {
        <= 0 => throw new ArgumentOutOfRangeException(nameof(width)),
        <= 640 => 512,
        <= 896 => 768,
        _ => 1024
    };

    public static int ProbeRows(int rows) => rows switch
    {
        <= 0 => throw new ArgumentOutOfRangeException(nameof(rows)),
        <= 3 => 1,
        <= 24 => 16,
        <= 48 => 32,
        <= 96 => 64,
        _ => 128
    };

    [JsonIgnore]
    public bool Valid => WeightBytes is 2 or 4 && Width is 512 or 768 or 1024 && Rows is 1 or 16 or 32 or 64 or 128 &&
        Forward.Valid && Backward is not { Valid: false } && Single.Valid &&
        (Rows != 1 || Forward == Single);
}
