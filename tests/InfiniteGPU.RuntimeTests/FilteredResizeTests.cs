using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class FilteredResizeTests
{
    [Theory]
    [InlineData(ResizeSampling.BicubicAligned)]
    [InlineData(ResizeSampling.BicubicHalfPixel)]
    [InlineData(ResizeSampling.AntialiasBilinear)]
    [InlineData(ResizeSampling.AntialiasBicubic)]
    public void FilterIsSeparableAndItsAdjointRetainsAllBoundaryContributions(ResizeSampling sampling)
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        foreach (bool shrinking in new[] { false, true })
        foreach (var direction in new[] { OperationKind.Resize, OperationKind.ResizeGradient })
        {
            ProbeKind key = new(direction, ScalarType.Float32)
                { Sampling = sampling, SpatialRank = 2, ShrinkingFilter = shrinking };
            var probe = FilteredResizeProbe.Build(key, 3);
            var (input, expected) = FilteredResizeProbe.Data(probe, key, 17);
            var result = runtime.Execute(probe, input, new(Processor.Cpu, false), default);
            var observed = MemoryMarshal.Cast<byte, float>(Assert.Single(result.Tensors));
            var oracle = MemoryMarshal.Cast<byte, float>(expected);
            Assert.Equal(oracle.Length, observed.Length);
            for (int i = 0; i < observed.Length; ++i)
                Assert.True(Math.Abs(observed[i] - oracle[i]) < 3e-6f * (1 + Math.Abs(oracle[i])));
            Assert.Throws<InvalidDataException>(() =>
                new Region([probe.Values[0]], [probe.Steps[0]], [1], probe.TensorBytes - 1));
        }

        bool aligned = sampling == ResizeSampling.BicubicAligned;
        long[] source = aligned ? [1, 2, 5, 3] : [1, 2, 8, 3];
        long[] size = aligned ? [3, 5] : [4, 6];
        var filter = new FilteredResize(sampling, source, size);
        var transpose = new ResizeAdjoint(filter, source);
        var image = new TensorSpec(ScalarType.Float32, source);
        var resized = new TensorSpec(ScalarType.Float32, filter.OutputShape(source));
        float[] x = [.. Enumerable.Range(0, image.Bytes / 4).Select(i => (float)Math.Sin(i))];
        float[] g = [.. Enumerable.Range(0, resized.Bytes / 4).Select(i => (float)Math.Cos(i))];

        float[] Evaluate(PortableOperation op, TensorSpec shape, float[] values)
        {
            var graph = new Region([shape], [new(op, [0])], [1], 1 << 20);
            var output = runtime.Execute(graph, [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()],
                new(Processor.Cpu, false), default);
            return MemoryMarshal.Cast<byte, float>(Assert.Single(output.Tensors)).ToArray();
        }

        double lhs = Evaluate(filter, image, x).Zip(g, (a, b) => (double)a * b).Sum();
        double rhs = Evaluate(transpose, resized, g).Zip(x, (a, b) => (double)a * b).Sum();
        Assert.True(Math.Abs(lhs - rhs) <= 5e-6 * (1 + Math.Abs(lhs)));
        Assert.Throws<InvalidDataException>(() => filter.OutputShape([2, 2, source[2], source[3]]));
    }

    [Fact]
    public void TransposedFiltersKeepEveryClampedTapAtEachSupportedScale()
    {
        foreach (var sampling in new[] { ResizeSampling.BicubicAligned, ResizeSampling.BicubicHalfPixel,
                     ResizeSampling.AntialiasBilinear, ResizeSampling.AntialiasBicubic })
        foreach (int factor in new[] { 2, 4, 8, 16 })
        foreach (int width in new[] { 1, 2, 3, 5, 17 })
        foreach (bool shrink in new[] { false, true })
        {
            int offset = sampling == ResizeSampling.BicubicAligned ? 1 : 0;
            int from = width + offset, to = factor * width + offset;
            if (shrink) (from, to) = (to, from);
            var filter = new FilteredResize(sampling, [1, 1, 1, from], [1, to]);
            int stride = filter.Taps(3, false), inverseStride = filter.Taps(3, true);
            var forward = new long[to * stride];
            var backward = new long[from * inverseStride];
            var values = new float[forward.Length];
            var transpose = new float[backward.Length];
            var active = new byte[forward.Length];
            var present = new byte[backward.Length];
            filter.Fill(3, false, forward, values, active, default);
            filter.Fill(3, true, backward, transpose, present, default);
            var cursor = new int[from];
            for (int i = 0; i < forward.Length; ++i)
            {
                if (active[i] == 0) continue;
                int source = checked((int)forward[i]);
                int index = source * inverseStride + cursor[source]++;
                Assert.Equal(1, present[index]);
                Assert.Equal(i / stride, backward[index]);
                Assert.Equal(values[i], transpose[index]);
            }
            Assert.Equal(cursor.Sum(), present.Count(x => x == 1));
        }
    }

    [Fact]
    public void BoundedTablesRejectImpreciseShapesAndCancelledBuilds()
    {
        Assert.Throws<NotSupportedException>(() =>
            new FilteredResize(ResizeSampling.AntialiasBilinear, [1, 1, 8, 4], [3, 2]));
        Assert.Throws<NotSupportedException>(() =>
            new FilteredResize(ResizeSampling.BicubicAligned, [1, 1, 8, 4], [1, 4]));
        Assert.Throws<InvalidDataException>(() =>
            new FilteredResize(ResizeSampling.BicubicHalfPixel, [1, 1, 1, 16384], [1, 16384]));
        var op = new FilteredResize(ResizeSampling.AntialiasBicubic, [1, 1, 8, 4], [4, 8]);
        int size = 8 * op.Taps(3, false);
        Assert.Throws<OperationCanceledException>(() =>
            op.Fill(3, false, new long[size], new float[size], new byte[size], new CancellationToken(true)));
        Assert.Throws<InvalidDataException>(() => op.Fill(3, false, [], [], [], default));
    }
}
