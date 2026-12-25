using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class TextWindowTests
{
    [Fact]
    public void PairedEstimatesMatchEveryFullOrShortWindow()
    {
        var random = new Random(418);
        for (int i = 0; i < 2_000; i++)
        {
            int left = random.Next(1, 200), right = random.Next(1, 200), limit = random.Next(5, 202);
            var pair = TextWindows.Pair(left, right, limit, 3, out int a, out int b);
            int tokens = 0, count = 0, longest = 0;
            for (int x = 0; x < left; x += a)
            for (int y = 0; y < right; y += b)
            {
                int length = Math.Min(left - x, a) + Math.Min(right - y, b) + 3;
                Assert.InRange(length, 5, limit);
                count++;
                tokens += length;
                longest = Math.Max(longest, length);
            }
            Assert.Equal(new TextWindows(count, tokens, longest), pair);
            Assert.Equal(tokens * 128L * 4 + 24L * count + 9 * Math.Min(4, count), pair.TransferBytes(128, 4));
        }
    }

    [Fact]
    public void TwoIndependentSentencesKeepTheirOwnSpecialTokens()
    {
        var windows = TextWindows.Single(1001, 512) + TextWindows.Single(15, 512);
        Assert.Equal(new TextWindows(3, 1022, 512), windows);
        Assert.Equal(1022 * 768L * 4 + 24 * 3 + 9 * 2, windows.TransferBytes(768, 2));
        Assert.Equal(long.MaxValue, new TextWindows(long.MaxValue, long.MaxValue, 32).TransferBytes(128, 2));
        Assert.Throws<InvalidDataException>(() => TextWindows.Pair(1, 4, 4, 3, out _, out _));
    }

    [Theory]
    [InlineData(TextPositionBias.None)]
    [InlineData(TextPositionBias.Buckets)]
    [InlineData(TextPositionBias.RelativeKey)]
    [InlineData(TextPositionBias.RelativeKeyQuery)]
    public void SmallerAttentionTilesKeepTheSameContextOnEveryLayer(TextPositionBias bias)
    {
        var encoder = new TextEncoderGeometry(2, false, bias);
        var model = new PipelineNetwork(PipelineFamily.Encoder, 6, 384, 1536, 6, 2050) { TextEncoder = encoder };
        long[] full = encoder.Workspace(model, 2048, 2048, 0), reduced = encoder.Workspace(model, 4096, 8, 0);
        Assert.Equal(2048, encoder.Capacity(model.Positions, 4096));
        Assert.Equal(full[0], reduced[0]);
        Assert.Equal(full[^1], reduced[^1]);
        Assert.All(reduced[1..^1], peak => Assert.True(peak < full[1]));
        Assert.Equal(full, encoder.Workspace(model, 4096, 65536, 0));
    }
}
