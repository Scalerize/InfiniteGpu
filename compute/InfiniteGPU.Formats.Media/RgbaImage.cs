namespace InfiniteGPU.Media;

/// <summary>A borrowed, unpremultiplied RGBA8888 frame. Padding at the end of the last row is optional.</summary>
internal readonly ref struct RgbaImage
{
    internal ReadOnlySpan<byte> Pixels { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal int RowBytes { get; }

    internal RgbaImage(ReadOnlySpan<byte> pixels, int width, int height, int rowBytes)
    {
        if (width <= 0 || height <= 0 || rowBytes < width * 4L ||
            (height - 1L) * rowBytes + width * 4L > pixels.Length)
            throw new InvalidDataException("Invalid RGBA frame dimensions or stride.");
        Pixels = pixels;
        Width = width;
        Height = height;
        RowBytes = rowBytes;
    }

    internal ReadOnlySpan<byte> Row(int y) => Pixels.Slice(checked(y * RowBytes), Width * 4);

    internal static int Area(int width, int height, int channels, int length)
    {
        if (width <= 0 || height <= 0 || channels <= 0 ||
            width * (long)height > int.MaxValue / channels || width * height * channels != length)
            throw new InvalidDataException("Invalid destination dimensions.");
        return width * height;
    }
}
