using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class VisualSamplingTests
{
    [Fact]
    public void ActualPhotoDimensionsPreserveTheProcessorsResize()
    {
        var sampler = new HybridVisionSampling(65536, 2097152);
        foreach (var (h, w) in new[] { (1, 1), (32, 2034), (640, 480), (3200, 2048), (4096, 185) })
        {
            var photo = sampler.Resize(h, w, 1, 32, 1, 16_000_000, 1536);
            Assert.Equal(photo.Width * photo.Height, sampler.MaxGroupPixels(h, w, 32, 2, 16_000_000, 1536, false));
        }
    }

    [Fact]
    public void BoundIncludesEveryTemporalGroupAndAspectRatio()
    {
        var random = new Random(8721);
        for (int i = 0; i < 2048; ++i)
        {
            int h = i % 4 == 0 ? 1 : random.Next(1, 8192);
            int w = i % 7 == 0 ? 1 : random.Next(1, 8192);
            int factor = new[] { 4, 14, 28, 32 }[random.Next(4)];
            int temporal = random.Next(1, 6);
            int area = factor * factor;
            int limit = area * random.Next(1, 4096);
            var sampler = new HybridVisionSampling(area * random.Next(1, 128),
                area * random.Next(500, 30000), CapPixelsPerFrame: i % 3 == 0, MaxVideoTokens: 1024);
            int maximum = sampler.MaxGroupPixels(h, w, factor, temporal, limit, 4096, true);
            for (int samples = 1; samples <= 96; samples++)
            {
                var size = sampler.Resize(h, w, samples, factor, temporal, limit, 4096);
                Assert.InRange(size.Height * size.Width, area, maximum);
            }
        }
    }
}
