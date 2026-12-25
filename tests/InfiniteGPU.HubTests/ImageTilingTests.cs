using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ImageTilingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MeasuredGridCoversAllCropsAndTheOptionalOverview(bool thumbnail)
    {
        var sizing = new ImageTiling(32, 1, 512, 512, 2, 20, 1, thumbnail, true);
        var model = new FoldedPatches("vision.", "projection", 16, 16, 2, 2, 128, 512, 8, 1e-5,
            "gelu", 128, 256, false, 1e-5, "gelu", sizing);
        const int area = 16_000_000, side = 8192;
        var ceiling = model.MaxGrid(area, side);
        var batch = default(HybridVisionBounds);
        foreach (var (h, w) in new[] { (480, 640), (1991, 1002), (631, 7111), (1024, 1024), (240, 240) })
        {
            var grid = sizing.Select(h, w, area, side);
            var measured = model.Measure(grid);
            int perCrop = 512 / model.Patch * (512 / model.Patch);
            long overview = grid.Height / model.Patch * (grid.Width / model.Patch);
            long expected = grid.Tiles == 1 ? overview : perCrop * grid.Tiles + (thumbnail ? overview : 0);
            Assert.Equal(expected, measured.TotalRows);
            Assert.Equal(grid.Count, measured.Groups);
            Assert.Equal(measured, model.MaxGrid(area, side, measured));
            long characters = grid.Tiles == 1 ? 0 : Enumerable.Range(0, grid.Tiles).Sum(i =>
                ImageTiling.TileMarker(1 + i / grid.Columns, 1 + i % grid.Columns).Length) +
                (thumbnail ? ImageTiling.ThumbnailMarker.Length : 0);
            Assert.InRange(characters, 0, sizing.MarkerBytes(grid.Count));
            Assert.True(ceiling.Contains(measured));
            batch = batch.Include(measured);
            Assert.True(batch.Contains(measured));
        }
        var first = model.Measure(sizing.Select(480, 640, area, side));
        Assert.False(first.Contains(batch));
        Assert.Equal(1200, first.GroupRows);
        Assert.Equal(1, first.Groups);
        Assert.Throws<InvalidDataException>(() => model.MaxGrid(area, side, first with { Groups = ceiling.Groups + 1 }));
        Assert.Throws<InvalidDataException>(() => model.MaxGrid(area, side, first with { TotalRows = 1 }));
    }

    [Fact]
    public void AspectSearchMatchesEveryAdmissibleRectangle()
    {
        var random = new Random(4302);
        for (int i = 0; i < 1200; ++i)
        {
            int min = random.Next(2, 12), max = random.Next(min, 401);
            var sizing = new ImageTiling(4, 1, 16, 16, min, max, .001, true, true);
            int h = random.Next(4, 4096), w = random.Next(4, 4096);
            if (i % 5 == 0) h = w;
            var grid = sizing.Select(h, w, 1_000_000, 65536);
            Assert.InRange(grid.Tiles, min, max);
            Assert.True(grid.Thumbnail);
            Assert.Equal(grid.Count, grid.Tiles + 1);
            double best = double.PositiveInfinity;
            int count = 0;
            for (int size = min; size <= max; size++)
            for (int r = 1; r <= size; ++r)
            {
                if (size % r != 0) continue;
                double diff = Math.Abs((double)w / h - (double)(size / r) / r);
                if (diff < best || diff == best && (long)h * w > 128L * size)
                {
                    best = diff;
                    count = size;
                }
            }
            Assert.Equal(best, Math.Abs((double)w / h - (double)grid.Columns / grid.Rows));
            Assert.Equal(count, grid.Tiles);
            Assert.InRange(grid.Width * grid.Height / 16, 1, 16);
        }
    }

    [Theory]
    [InlineData(480, 640, 1, 1, 1)]
    [InlineData(768, 1536, 2, 4, 9)]
    [InlineData(640, 1280, 1, 2, 3)]
    [InlineData(1536, 768, 4, 2, 9)]
    [InlineData(1536, 1536, 3, 3, 10)]
    [InlineData(1000, 1000, 2, 2, 5)]
    public void ThumbnailAndCropsAlwaysAlignToPatchGroups(int height, int width, int rows, int columns, int count)
    {
        var model = new ImageTiling(32, 64, 256, 512, 2, 10, 2, true, true);
        var plan = model.Select(height, width, 64_000_000, 32768);
        Assert.Equal((rows, columns, count), (plan.Rows, plan.Columns, plan.Count));
        Assert.Equal(0, plan.Width % 32);
        Assert.Equal(0, plan.Height % 32);
        Assert.InRange((plan.Width / 32) * (plan.Height / 32), 64, model.MaxTokens);
        var noThumbnail = (model with { Thumbnail = false }).Select(height, width, 64_000_000, 32768);
        Assert.Equal(rows * columns, noThumbnail.Count);
    }

    [Fact]
    public void PhysicalLimitsIncludeTheWholeResizeBuffer()
    {
        var model = new ImageTiling(32, 64, 256, 512, 2, 10, 2, true, true);
        Assert.Throws<InvalidDataException>(() => model.Select(640, 1280, 524287, 1024));
        Assert.Throws<InvalidDataException>(() => model.Select(640, 1280, 524288, 1023));
        Assert.Equal(3, model.Select(640, 1280, 524288, 1024).Count);
        Assert.Throws<InvalidDataException>(() => model.Select(1, 1, 1023, 32));
        Assert.Throws<InvalidDataException>(() => model.Select(0, 1, 4096, 32));
    }
}
