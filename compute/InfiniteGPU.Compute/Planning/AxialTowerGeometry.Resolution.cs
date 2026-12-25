namespace InfiniteGPU.Compute.Planning;

public sealed partial record AxialTowerGeometry
{
    // The local window stays native even when interpolation allows a larger raster.
    public int? MaxImageTokens { get; init; }
    public int? MaxFrameTokens { get; init; }
    public int? MaxFrames { get; init; }

    public int ImageGridRows(int maxPixels, int maxSide, int height = 0, int width = 0, bool video = false)
    {
        if (!video && !MaxImageTokens.HasValue) return 0;
        int limit = TokenLimit(maxPixels, maxSide, video);
        if (height <= 0 || width <= 0) return checked(limit * MergeSize * MergeSize);
        var size = Resize(height, width, checked(PatchSize * MergeSize), limit, maxSide);
        return checked((size.Height / PatchSize) * (size.Width / PatchSize));
    }

    public (int Height, int Width) ImageSize(int sourceHeight, int sourceWidth, int maxPixels, int maxSide,
        bool video = false) => Resize(sourceHeight, sourceWidth, checked(PatchSize * MergeSize),
            TokenLimit(maxPixels, maxSide, video), maxSide);

    private int TokenLimit(int maxPixels, int maxSide, bool video)
    {
        int factor = checked(PatchSize * MergeSize);
        int edge = maxSide / factor;
        int tokens = (video ? MaxFrameTokens : MaxImageTokens) ?? Tokens;
        int limit = (int)Math.Min(tokens, Math.Min(maxPixels / factor / factor, (long)edge * edge));
        if (limit < 1) throw new InvalidDataException("The smallest patch exceeds the image policy.");
        return limit;
    }

    public static (int Height, int Width) Resize(int sourceHeight, int sourceWidth, int factor, int tokens, int maxSide)
    {
        int maximum = maxSide / factor;
        if (maximum < 1 || tokens < 1) throw new InvalidDataException("Insufficient image resolution budget.");
        double height = (double)sourceHeight / factor, width = (double)sourceWidth / factor;
        double scale = Math.Min(1, Math.Min(Math.Sqrt(tokens / (height * width)), maximum / Math.Max(height, width)));
        height *= scale;
        width *= scale;
        double ratio = (double)sourceHeight / sourceWidth, error = double.PositiveInfinity;
        int rows = 1, columns = 1;
        for (int h = 0; h <= 1; h++)
        for (int w = 0; w <= 1; w++)
        {
            int y = Math.Clamp((int)(h == 0 ? Math.Floor(height) : Math.Ceiling(height)), 1, Math.Min(maximum, tokens));
            int x = Math.Clamp((int)(w == 0 ? Math.Floor(width) : Math.Ceiling(width)), 1, Math.Min(maximum, tokens));
            if ((long)x * y > tokens) continue;
            double delta = Math.Abs((double)y / x - ratio);
            if (delta >= error) continue;
            (rows, columns, error) = (y, x, delta);
        }
        return (checked(rows * factor), checked(columns * factor));
    }
}
