namespace InfiniteGPU.Backend.Features.Templates.Domain;

/// <summary>Raw decoded dimensions. An unknown dimension leaves the full processing budget in force.</summary>
internal readonly record struct SourceResolution(int Width, int Height)
{
    internal int Pixels => (int)Math.Min(int.MaxValue, (long)Width * Height);

    internal static SourceResolution From(uint width, uint height)
        => width == 0 || height == 0 ? default : new((int)Math.Min(width, int.MaxValue), (int)Math.Min(height, int.MaxValue));
}
