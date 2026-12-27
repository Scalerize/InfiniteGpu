using InfiniteGPU.Desktop.Services.Inference;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class VideoTensorTests
{
    [Fact]
    public void RgbFramesKeepOrderAndChannelsThroughTheMp4Writer()
    {
        if (!OperatingSystem.IsWindows()) return;
        const int area = 16 * 32;
        var samples = new float[3 * area * 3];
        for (int i = 0; i < 3; i++)
            samples.AsSpan((i * 3 + i) * area, area).Fill(1);
        byte[] bytes = MediaTensor.EncodeVideo(samples, [1, 3, 3, 16, 32], 1 << 20, default);
        Assert.Equal("ftyp"u8.ToArray(), bytes[4..8]);
        var rgb = MediaTensor.Decode("frames", bytes, "mp4", null, 1 << 20, default).AsTensor<float>();
        Assert.Equal([3, 3, 16, 32], rgb.Dimensions.ToArray());
        var actual = rgb.ToArray();
        Assert.Equal(samples.Length, actual.Length);
        Assert.InRange(samples.Zip(actual, (expected, observed) => MathF.Abs(expected - observed)).Max(), 0, 0.06f);
        samples[0] = float.NaN;
        Assert.Throws<InvalidDataException>(() => MediaTensor.EncodeVideo(samples, [3, 3, 16, 32], 1 << 20, default));
    }

    [Fact]
    public void RejectsMixedBatchesWrongShapesAndCancellationBeforeAllocatingFrames()
    {
        var samples = new float[32 * 16 * 3];
        Assert.Throws<InvalidDataException>(() => MediaTensor.EncodeVideo(samples, [2, 1, 3, 8, 32], 1 << 20, default));
        Assert.Throws<InvalidDataException>(() => MediaTensor.EncodeVideo(samples, [1, 8, 8, 24], 1 << 20, default));
        Assert.Throws<InvalidDataException>(() => MediaTensor.EncodeVideo(samples, [1, 3, 1, 512], 1 << 20, default));
        Assert.Throws<OperationCanceledException>(() =>
            MediaTensor.EncodeVideo(samples, [1, 3, 16, 32], 1 << 20, new CancellationToken(true)));
    }
}
