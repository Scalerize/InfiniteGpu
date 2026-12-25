using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public readonly record struct ImageGrid(int Height, int Width, int Rows, int Columns, bool Thumbnail)
{
    public int Tiles => checked(Rows * Columns);
    public int Count => checked(Tiles + (Thumbnail ? 1 : 0));
}

/// <summary>Aspect-preserving patch resolution with an optional grid of independently encoded crops.
/// Dimensions are expressed in pixels, token counts refer to the merged grid.</summary>
public sealed record ImageTiling(int Factor, int MinTokens, int MaxTokens, int TileSize, int MinTiles, int MaxTiles,
    double PixelTolerance, bool Thumbnail, bool SpecialTokens)
{
    [JsonIgnore] public int TileTokens => checked(TileSize / Factor * (TileSize / Factor));

    public const string ThumbnailMarker = "<|img_thumbnail|>";

    public static string TileMarker(int row, int column) =>
        FormattableString.Invariant($"<|img_row_{row}_col_{column}|>");

    // Row and column indices start at one and neither can exceed the number of crops.
    internal long MarkerBytes(int groups)
    {
        if (!SpecialTokens || groups <= 1) return 0;
        int tiles = Thumbnail ? groups - 1 : groups;
        int digits = 1;
        for (int n = tiles; n >= 10; n /= 10) digits++;
        return (long)tiles * ("<|img_row__col_|>".Length + 2 * digits) + (Thumbnail ? ThumbnailMarker.Length : 0);
    }

    internal static ImageTiling Read(JsonElement config, int factor, int fallbackTokens, ImageTiling? defaults = null)
    {
        int Integer(string key, int fallback) =>
            config.TryGetProperty(key, out var item) && item.ValueKind != JsonValueKind.Null ? item.GetInt32() : fallback;
        bool Flag(string key, bool fallback) =>
            config.TryGetProperty(key, out var item) && item.ValueKind != JsonValueKind.Null ? item.GetBoolean() : fallback;
        bool split = Flag("do_image_splitting", defaults?.MaxTiles > 1);
        int min = Integer("min_image_tokens", defaults?.MinTokens ?? 1);
        int max = Integer("max_image_tokens", defaults?.MaxTokens ?? fallbackTokens);
        // A Hub model can declare splitting in config.json and the crop size in its processor file.
        bool hasSize = config.TryGetProperty("tile_size", out var pixels) && pixels.ValueKind != JsonValueKind.Null;
        int size = hasSize ? pixels.GetInt32() : defaults?.TileSize ?? 0;
        if (!split && !hasSize && size == 0) size = factor;
        int first = split ? Integer("min_tiles", defaults?.MinTiles ?? 1) : 1;
        int last = split ? Integer("max_tiles", defaults?.MaxTiles ?? 1) : 1;
        double tolerance = config.TryGetProperty("max_pixels_tolerance", out var value)
            ? value.GetDouble() : defaults?.PixelTolerance ?? 1;
        if (min < 1 || max < min || first < 1 || last < first || !double.IsFinite(tolerance) || tolerance <= 0 ||
            factor < 1 || size < 0 || hasSize && size == 0 || size % factor != 0 ||
            (long)size * size > int.MaxValue || (long)max * factor > int.MaxValue)
            throw new NotSupportedException(TensorProgram.Incomplete);
        return new(factor, min, max, size, first, last, tolerance, Flag("use_thumbnail", defaults?.Thumbnail ?? false),
            Flag("use_image_special_tokens", defaults?.SpecialTokens ?? true));
    }

    public ImageGrid Select(int height, int width, int maxPixels, int maxSide)
    {
        if (TileSize <= 0 || height < 1 || width < 1 || maxSide < Factor || maxPixels < (long)Factor * Factor)
            throw new InvalidDataException("Invalid image dimensions or pixel budget.");
        int rows = Math.Max(1, (int)Math.Round((double)height / Factor));
        int columns = Math.Max(1, (int)Math.Round((double)width / Factor));
        long cells = (long)rows * columns;
        var (across, down) = MaxTiles > 1 && cells > MaxTokens * PixelTolerance ? Tiles(height, width) : (1, 1);
        if (cells > MaxTokens || cells < MinTokens)
        {
            bool reduce = cells > MaxTokens;
            double scale = Math.Sqrt((reduce ? MaxTokens : MinTokens) / ((double)height * width));
            int Size(int pixels) => Math.Max(1, checked((int)(reduce ? Math.Floor(pixels * scale) : Math.Ceiling(pixels * scale))));
            rows = Size(height);
            columns = Size(width);
        }
        // Extremely narrow images can overshoot by one row or column after rounding.
        if ((long)rows * columns > MaxTokens)
        {
            if (rows > columns) rows = Math.Max(1, MaxTokens / columns);
            else columns = Math.Max(1, MaxTokens / rows);
        }
        var grid = new ImageGrid(checked(rows * Factor), checked(columns * Factor), down, across,
            Thumbnail && (across > 1 || down > 1));
        if (grid.Height > maxSide || grid.Width > maxSide || (long)grid.Width * grid.Height > maxPixels ||
            grid.Tiles > 1 && ((long)across * TileSize > maxSide || (long)down * TileSize > maxSide ||
                (long)grid.Tiles * TileSize * TileSize > maxPixels))
            throw new InvalidDataException("The selected patch grid exceeds the image policy.");
        return grid;
    }

    // One of the grid axes is at most sqrt(MaxTiles). For a given axis the aspect ratio is
    // monotone, so only the two neighbours of its optimum can win, including the endpoints.
    private (int Across, int Down) Tiles(int height, int width)
    {
        int bestWidth = 1, bestHeight = 1;
        double aspect = (double)width / height, best = double.PositiveInfinity;
        long source = (long)height * width;
        for (int axis = 1; axis <= MaxTiles / axis; ++axis)
        {
            int min = 1 + (MinTiles - 1) / axis, max = MaxTiles / axis;
            if (min > max) continue;
            double w = Math.Clamp(aspect * axis, min, max);
            double h = Math.Clamp(axis / aspect, min, max);
            Consider((int)Math.Floor(w), axis);
            Consider((int)Math.Ceiling(w), axis);
            Consider(axis, (int)Math.Floor(h));
            Consider(axis, (int)Math.Ceiling(h));
        }
        return (bestWidth, bestHeight);

        void Consider(int w, int h)
        {
            double error = Math.Abs(aspect - (double)w / h);
            if (error > best) return;
            if (error == best)
            {
                int current = bestWidth * bestHeight, next = w * h;
                bool preferLarge = source > .5 * TileSize * TileSize * Math.Max(next, current);
                if (preferLarge ? next <= current : next >= current) return;
            }
            best = error;
            bestWidth = w;
            bestHeight = h;
        }
    }
}
