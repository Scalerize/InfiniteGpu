using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class HistogramGridTests
{
    [Theory]
    [InlineData(2, 1)]
    [InlineData(2, 8)]
    [InlineData(2, 4099)]
    [InlineData(3, 4099)]
    [InlineData(4, 4099)]
    [InlineData(7, 37)]
    [InlineData(8, 4099)]
    public void RangesMatchIndependentColumnScans(int axes, int rows)
    {
        float[] data = [.. Enumerable.Range(0, axes * rows).Select(i => (i * 77 % 113 - 56) * 0.125f)];
        data[^1] = -65504;
        var minima = new float[axes];
        var maxima = new float[axes];
        ManagedArithmetic.ColumnRanges(data, axes, minima, maxima, default);
        for (int column = 0; column < axes; ++column)
        {
            var entries = Enumerable.Range(0, rows).Select(i => data[i * axes + column]).ToArray();
            Assert.Equal(entries.Min(), minima[column]);
            Assert.Equal(entries.Max(), maxima[column]);
        }
        data[0] = float.NaN;
        ManagedArithmetic.ColumnRanges(data, axes, minima, maxima, default);
        Assert.True(float.IsNaN(minima[0]));
        Assert.True(float.IsNaN(maxima[0]));
    }

    [Fact]
    public void AllAndOnlyMatchingNeighbouringProjectionsShareTheGrid()
    {
        var samples = new TensorSpec(ScalarType.Float32, [5, 2]);
        float[] input = [0, 0, 0, 3, 2, 4, 2, 0, 2, 1];
        var data = MemoryMarshal.AsBytes(input.AsSpan()).ToArray();
        Histogram Axis(int i, int bins = 4) => new(HistogramMethod.Uniform, [2, bins], true, edgeAxis: i);
        var shared = new Region([samples], [new(Axis(-1), [0]), new(Axis(0), [0]), new(Axis(1), [0])], [1, 2, 3], 8192);
        var program = PortableRegionGraph.Read(PortableRegionGraph.Compile(shared));
        var all = RegionRuntime.ManagedOnly.Execute(program, [data], default, default).Tensors;
        long separate = 0;
        for (int port = 0; port < 3; ++port)
        {
            var single = new Region([samples], [new(Axis(port - 1), [0])], [1], 8192);
            var expected = RegionRuntime.ManagedOnly.Execute(single, [data], default, default).Tensors.Single();
            Assert.Equal(expected, all[port]);
            separate += RegionWork.Estimate(single);
        }
        Assert.True(RegionWork.Estimate(program) < separate);
        var different = new Region([samples, samples],
            [new(Axis(-1), [0]), new(Axis(0), [1]), new(Axis(1, 2), [1])], [2, 3, 4], 8192);
        Assert.False(different.SharesGrid(1));
        Assert.False(different.SharesGrid(2));
    }

    [Fact]
    public void OutputAndOperandListsMustMatchTheRealCoordinateWidth()
    {
        var schema = AtenOperations.Resolve("histogramdd", "int_bins")!;
        var sample = new TensorSpec(ScalarType.Float32, [5, 2]);
        var args = new AtenArguments(new AtenInteger("bins", 4));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, [sample], args,
            internalView: true, output: 1, listLength: 2));
        var linked = AtenOperations.Resolve("histogramdd", "TensorList_bins")!;
        var bins = new TensorSpec(ScalarType.Float32, [4]);
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(linked, [sample, bins, bins],
            new(), internalView: false, output: 1, listLength: 3));
    }

    [Theory]
    [InlineData("mm")]
    [InlineData("bmm")]
    [InlineData("addmm")]
    [InlineData("baddbmm")]
    public void ExplicitProductsNeverGrantAnUnrequestedType(string name)
    {
        var schema = AtenOperations.Resolve(name, "dtype")!;
        var tensor = new TensorSpec(ScalarType.Float32, name is "mm" or "addmm" ? [2, 2] : [2, 2, 2]);
        var inputs = Enumerable.Repeat(tensor, schema.Inputs.Length).ToArray();
        var mixed = new AtenArguments(new AtenType("out_dtype", ScalarType.Float16));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, inputs, mixed));
        var request = new AtenArguments(new AtenType("out_dtype", ScalarType.Float32));
        inputs[0] = new(ScalarType.Int32, tensor.Dimensions.AsSpan());
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(schema, inputs, request));
    }
}
