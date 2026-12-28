using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ResizeGradientTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(ResizeSampling.Nearest, 1)]
    [InlineData(ResizeSampling.Nearest, 2)]
    [InlineData(ResizeSampling.Nearest, 3)]
    [InlineData(ResizeSampling.LinearHalfPixel, 1)]
    [InlineData(ResizeSampling.LinearHalfPixel, 2)]
    [InlineData(ResizeSampling.LinearHalfPixel, 3)]
    [InlineData(ResizeSampling.LinearAligned, 1)]
    [InlineData(ResizeSampling.LinearAligned, 2)]
    [InlineData(ResizeSampling.LinearAligned, 3)]
    public void AccumulatesAllSpatialAxesAndChargesStaticTapTables(ResizeSampling mode, int rank)
    {
        bool align = mode == ResizeSampling.LinearAligned;
        long[] source = [1, 2, .. Enumerable.Repeat(2L, rank)];
        long[] target = [1, 2, .. Enumerable.Repeat(align ? 3L : 4L, rank)];
        ResizeOperation resize = mode == ResizeSampling.Nearest ? new NearestResize(source.Length, target, true)
            : new LinearResize(source.Length, target, true, align);
        var op = new ResizeAdjoint(resize, source);
        var slope = new TensorSpec(ScalarType.Float32, target);
        Region Build(long budget) => new([slope], [new(op, [0])], [1], budget);
        int volume = slope.Bytes / (2 * sizeof(float)), half = 1 << rank;
        int taps = align ? 3 : 4;
        long workspace = slope.Bytes + sizeof(long) * (2 + 3 * rank);
        long work = 2L * volume;
        if (!op.Nearest)
        {
            workspace = work = 0;
            int current = 2 * volume;
            for (int i = rank - 1; i >= 0; --i)
            {
                current = current / taps * 2;
                workspace += 3 * current * taps * sizeof(float) + 2 * taps * 13 + 12;
                if (i > 0) workspace += current * sizeof(float);
                work += 4 * current * taps;
            }
        }
        long bytes = slope.Bytes + 2L * half * sizeof(float) + workspace;
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Equal(work, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.Equal(source, region.Values[1].Dimensions.ToArray());
        var graph = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        float[] values = [.. Enumerable.Repeat(1f, volume), .. Enumerable.Repeat(-2f, volume)];
        float mass = (float)volume / half;
        byte[] expected = Bytes([.. Enumerable.Repeat(mass, half), .. Enumerable.Repeat(-2f * mass, half)]);
        byte[][] data = [Bytes(values)];
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(expected, Assert.Single(session.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void SingletonAndUnchangedAxesContributeOnceAndDummyTapsCannotSpreadNaN()
    {
        Check([1, 1, 1], [1, 1, 4], [1, 2, 3, 4], [10]);
        Check([1, 1, 2], [1, 1, 2], [1, 2], [1, 2]);
        Check([1, 1, 2], [1, 1, 4], [float.NaN, 2, 3, 4], [float.NaN, 6.75f]);
        Check([1, 1, 2], [1, 1, 8], [1, 2, 3, 4, 5, 6, 7, 8], [10.75f, 25.25f]);

        static void Check(long[] input, long[] output, float[] values, float[] expected)
        {
            var resize = new LinearResize(3, output, true, false);
            var op = new ResizeAdjoint(resize, input);
            var region = new Region([new(ScalarType.Float32, output)], [new(op, [0])], [1], 4096);
            using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
            var actual = Assert.Single(session.Run([Bytes(values)], default));
            Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(actual).ToArray());
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void EveryAdmittedScaleMatchesIndependentCoordinatesOnOddExtents(int scale)
    {
        foreach (var sampling in new[] { ResizeSampling.Nearest, ResizeSampling.LinearHalfPixel, ResizeSampling.LinearAligned })
        {
            bool aligned = sampling == ResizeSampling.LinearAligned;
            int width = aligned ? 2 * scale + 1 : 3 * scale;
            long[] target = [1, 1, width];
            ResizeOperation resize = sampling == ResizeSampling.Nearest ? new NearestResize(3, target, true)
                : new LinearResize(3, target, true, aligned);
            var op = new ResizeAdjoint(resize, [1, 1, 3]);
            var region = new Region([new(ScalarType.Float32, target)], [new(op, [0])], [1], 8192);
            float[] gradients = [.. Enumerable.Range(0, width).Select(i => (i % 7 - 3) * .125f)];
            float[] expected = new float[3];
            for (int j = 0; j < width; ++j)
            {
                if (op.Nearest) expected[j * 3 / width] += gradients[j];
                else
                {
                    // Sum each clipped triangular basis over output-cell centres.
                    double point = aligned ? 2d * j / (width - 1) : 3d * (j + .5) / width - .5;
                    for (int i = 0; i < expected.Length; ++i)
                    {
                        double distance = Math.Abs(i - Math.Clamp(point, 0, 2));
                        expected[i] += gradients[j] * (float)Math.Max(0, 1 - distance);
                    }
                }
            }
            using var cpu = OrtRegionBackend.Cpu(1).Compile(region, default);
            var actual = Assert.Single(cpu.Run([Bytes(gradients)], default));
            Assert.Equal(expected, MemoryMarshal.Cast<byte, float>(actual).ToArray());
        }
    }

    [Fact]
    public void MalformedSizesUnprovenScalesAndLargeCoordinateTablesAreRejected()
    {
        var schema = AtenOperations.Resolve("upsample_linear1d_backward", "")!;
        var output = new AtenIntegers("output_size", [4]);
        var size = new AtenIntegers("input_size", [1, 1, 2]);
        var align = new AtenFlag("align_corners", false);
        var gradient = new TensorSpec(ScalarType.Float32, [1, 1, 4]);
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [new(ScalarType.Float32, [1, 2, 4])],
            new(output, size, align)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [gradient],
            new(output, size, align, new AtenNumber("scales", 3))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [gradient],
            new(output, size, new AtenFlag("align_corners", true))));
        Assert.Throws<InvalidDataException>(() =>
            new ResizeAdjoint(new LinearResize(3, [1, 1, 131072], true, false), [1, 1, 65536]));
        Assert.Throws<InvalidDataException>(() =>
            new ResizeAdjoint(new NearestResize(3, [1, 2, 4], true), [1, 1, 2]));
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
