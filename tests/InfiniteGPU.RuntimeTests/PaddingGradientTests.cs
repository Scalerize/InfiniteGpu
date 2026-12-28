using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class PaddingGradientTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void CornerMassAndInputPlanesAreKeptSeparate(bool reflect, int rank)
    {
        var source = new TensorSpec(ScalarType.Float32, [2, 2, .. Enumerable.Repeat(3L, rank)]);
        var padded = new TensorSpec(ScalarType.Float32, [2, 2, .. Enumerable.Repeat(5L, rank)]);
        long[] pairs = [.. Enumerable.Repeat(1L, 2 * rank)];
        string mode = reflect ? "reflection" : "replication";
        var schema = AtenOperations.Resolve($"{mode}_pad{rank}d_backward", "")!;
        var op = Assert.IsType<PaddingGradient>(AtenOperations.Bind(schema, [padded, source],
            new(new AtenIntegers("padding", pairs))));
        var layout = new PaddingGradientLayout(op, padded, source);
        Assert.Equal(4, layout.Planes);
        int[] counts = reflect ? [1, 3, 1] : [2, 1, 2];
        var expected = new float[source.Bytes / sizeof(float)];
        var updates = new float[padded.Bytes / sizeof(float)];
        for (int plane = 0; plane < layout.Planes; ++plane)
        {
            Array.Fill(updates, plane + 1f, plane * layout.PaddedVolume, layout.PaddedVolume);
            for (int i = 0; i < layout.Volume; ++i)
            {
                int occurrences = 1;
                for (int n = i, a = 0; a < rank; ++a, n /= 3) occurrences *= counts[n % 3];
                expected[plane * layout.Volume + i] = occurrences * (plane + 1);
            }
        }
        byte[][] data = [MemoryMarshal.AsBytes(updates.AsSpan()).ToArray(), new byte[source.Bytes]];
        MemoryMarshal.Cast<byte, float>(data[1]).Fill(float.NaN); // Its shape alone is used.
        var answer = MemoryMarshal.AsBytes(expected.AsSpan()).ToArray();
        var bytes = padded.Bytes + 2L * source.Bytes + layout.Workspace;
        var region = Program(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Equal(layout.Work, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Program(bytes - 1));
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(answer, cpu.Execute(region, data, default, default).Tensors.Single());
        StrictGpuOracle.VerifyIfRequested(log, region, data, [answer]);

        Region Program(long max) => new([padded, source], [new(op, [0, 1])], [2], max);
    }

    [Fact]
    public void LimitsCheckTheSpatialTableBeforeBuildingAnyInitializer()
    {
        var op = new PaddingGradient(new([0, 1, 0, 1], BorderMode.Edge), 1);
        var max = new TensorSpec(ScalarType.Float32, [4, 262144]);
        var source = new TensorSpec(ScalarType.Float32, [4, 262142]);
        var layout = new PaddingGradientLayout(op, max, source);
        Assert.Equal(262144, layout.PaddedVolume);
        Assert.Equal(0, layout.SourceIndex(0));
        Assert.Equal(262141, layout.SourceIndex(262143));
        Assert.Throws<ArgumentOutOfRangeException>(() => layout.SourceIndex(262144));
        Assert.Throws<NotSupportedException>(() => new PaddingGradientLayout(op,
            new(ScalarType.Float32, [1, 262145]), new(ScalarType.Float32, [1, 262143])));
        Assert.Throws<InvalidDataException>(() => new PaddingGradientLayout(op, source, source));
        Assert.Throws<InvalidDataException>(() => new PaddingGradient(new([1, 0, 0, 1], BorderMode.Reflect), 1));
        Assert.Throws<InvalidDataException>(() => new PaddingGradient(new([0, 1, 0, 1]), 1));
        var reflect = new PaddingGradient(new([0, 2, 0, 0], BorderMode.Reflect), 1);
        Assert.Throws<InvalidDataException>(() => new PaddingGradientLayout(reflect,
            new(ScalarType.Float32, [2, 4]), new(ScalarType.Float32, [2, 2])));
        Assert.Throws<InvalidDataException>(() => new PaddingGradientLayout(op, new(ScalarType.Int64, [4, 262144]), source));
    }
}
