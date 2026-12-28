using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Media;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class MediaFormatTests
{
    // One padded row, followed by a row without trailing padding.
    private static byte[] Frame() =>
    [
        255, 0, 0, 255, 0, 255, 0, 255, 0xfa, 0xf0, 0xab,
        0, 0, 255, 255, 255, 255, 255, 255
    ];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FilterIgnoresRowPaddingIncludingOnLastRow(int filter)
    {
        var image = new RgbaImage(Frame(), 2, 2, 11);
        byte[] destination = new byte[16];
        ImageFilters.Resize(image, 2, 2, filter, destination, default);
        Assert.Equal<byte>([.. image.Row(0), .. image.Row(1)], destination);
        ImageFilters.Resize(image, 1, 1, filter, destination.AsSpan(0, 4), default);
        Assert.Equal<byte>([128, 128, 128, 255], destination.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public void TransparentPixelsStayPremultipliedUntilRgbMatting()
    {
        var image = new RgbaImage(new byte[] { 255, 0, 255, 0 }, 1, 1, 4);
        Span<float> pixel = stackalloc float[4];
        ImageSamples.Normalize(image, 1, 1, pixel, default);
        Assert.Equal(-.485f / .229f, pixel[0], 5);
        Assert.Equal(-.456f / .224f, pixel[1], 5);
        Assert.Equal(-.406f / .225f, pixel[2], 5);
        Assert.Equal(0f, pixel[3]);
        ImageSamples.Rgb(image, 1, pixel[..3], default);
        Assert.Equal((.5f - .485f) / .229f, pixel[0], 5);
        Assert.Equal((.5f - .456f) / .224f, pixel[1], 5);
        Assert.Equal((.5f - .406f) / .225f, pixel[2], 5);
    }

    [Fact]
    public void NormalizedPlanesUseTheDecodedImageStride()
    {
        var image = new RgbaImage(Frame(), 2, 2, 11);
        Span<float> planes = stackalloc float[16];
        ImageSamples.Normalize(image, 2, 2, planes, default);
        Span<float> opaque = stackalloc float[12];
        ImageSamples.Rgb(image, 2, opaque, default);
        for (int i = 0; i < opaque.Length; ++i) Assert.Equal(opaque[i], planes[i], 5);
        Assert.Equal(1, planes[15]);
        Assert.Equal((1 - .406f) / .225f, planes[10], 5);
    }

    [Theory]
    [InlineData(1, 1, 3)]
    [InlineData(1, 0, 4)]
    [InlineData(2, 2, 12)]
    [InlineData(int.MaxValue, int.MaxValue, int.MaxValue)]
    public void RejectsInvalidFrameBeforeTouchingPixels(int width, int height, int rowBytes)
    {
        Assert.Throws<InvalidDataException>(() => { _ = new RgbaImage(Frame(), width, height, rowBytes); });
    }

    [Fact]
    public void RefusesAliasedOrMismatchedDestinations()
    {
        var data = Frame();
        var copy = data.ToArray();
        Assert.Throws<InvalidDataException>(() =>
            ImageFilters.Resize(new(data, 2, 2, 11), 2, 2, 1, data.AsSpan(0, 16), default));
        Assert.Throws<InvalidDataException>(() =>
            ImageSamples.Rgb(new(data, 2, 2, 11), int.MaxValue, new float[3], default));
        Assert.Throws<InvalidDataException>(() =>
            ImageSamples.Normalize(new(data, 2, 2, 11), 2, 2, new float[15], default));
        Assert.Equal(copy, data);
    }

    [Fact]
    public void CancelBeforePreparingFilterOrWritingSamples()
    {
        var token = new CancellationToken(canceled: true);
        byte[] destination = new byte[16];
        Assert.Throws<OperationCanceledException>(() =>
            ImageFilters.Resize(new(Frame(), 2, 2, 11), 2, 2, 3, destination, token));
        Assert.Throws<OperationCanceledException>(() =>
            ImageSamples.Rgb(new(Frame(), 2, 2, 11), 2, new float[12], token));
        Assert.All(destination, value => Assert.Equal(0, value));
    }

    [Fact]
    public void QuoteAndWorkerReadTheSameWaveHeader()
    {
        byte[] data = new byte[PcmWave.HeaderSize + 32];
        PcmWave.WriteHeader(data, 16000, 32);
        Assert.Equal(AudioProbeResult.Complete,
            WaveHeader.Probe(data.AsSpan(0, PcmWave.HeaderSize), data.Length, out var quote));
        using var stream = new MemoryStream(data, writable: false);
        Assert.True(WaveHeader.TryRead(stream, out var worker));
        Assert.Equal(quote, worker);
        Assert.Equal(16, quote.Frames);
        Assert.Equal(16000, quote.SampleRate);
        Assert.Equal(WaveEncoding.Pcm, quote.Encoding);
        Assert.Equal(AudioProbeResult.Invalid, WaveHeader.Probe(data, data.Length - 1, out _));
    }

    [Fact]
    public void PortableReadersDoNotLoadAnExecutionProvider()
    {
        var assembly = typeof(WaveHeader).Assembly;
        Assert.Same(assembly, typeof(FlacHeader).Assembly);
        Assert.Same(assembly, typeof(ImageFilters).Assembly);
        Assert.All(assembly.GetReferencedAssemblies(), reference =>
            Assert.StartsWith("System.", reference.Name!, StringComparison.Ordinal));
    }
}
