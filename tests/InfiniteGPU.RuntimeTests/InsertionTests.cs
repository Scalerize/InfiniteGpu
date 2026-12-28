using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class InsertionTests(ITestOutputHelper log)
{
    private static readonly TensorSpec Sorted = new(ScalarType.Float32, [2, 3]);
    private static readonly TensorSpec Queries = new(ScalarType.Float32, [2, 2]);
    private static readonly RegionRuntime Cpu = new([OrtRegionBackend.Cpu(1)]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SearchesEachRowAndReservesOnlyLogarithmicWork(bool right)
    {
        var op = new SortedInsertion(right);
        var pairs = new InsertionLayout(Sorted, Queries);
        Assert.Equal(2, pairs.Rounds);
        Assert.Equal(640, pairs.Workspace);
        var region = new TensorRegion([Sorted, Queries], [new(op, [0, 1])], [2], 712);
        Assert.Equal(712, region.TensorBytes);
        Assert.Equal(118, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => new TensorRegion([Sorted, Queries], region.Steps, [2], 711));
        byte[][] data = [Bytes(-2, 0, 0, -1, 0, 3), Bytes(0, float.NaN, -4, 2)];
        var result = Cpu.Execute(region, data, default, default).Tensors;
        long[] expected = right ? [3, 3, 0, 2] : [1, 3, 0, 2];
        Assert.Equal(expected, MemoryMarshal.Cast<byte, long>(Assert.Single(result)).ToArray());
        StrictGpuOracle.VerifyIfRequested(log, region, data, [result[0]]);
    }

    [Fact]
    public void AScalarCanBeInsertedAfterTheLastOfTheBoundariesButNoFurther()
    {
        FxAtenCall call = new("bucketize", "Scalar", [0], new(new AtenInteger("self", 9)));
        FxRegion source = new(0, 1, [new(FxOp.Aten, 0, Call: call)], [1]);
        var binding = FxBinding.ForExecution(source, [new(FxElementType.Float32, [3], Bytes(-4, 0, 8))],
            4096, false, default);
        binding.ValidateOutputs([Index(3)]);
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Index(4)]));
        Assert.Throws<InvalidDataException>(() => binding.ValidateOutputs([Index(-1)]));
        static FxTensor Index(long n) => new(FxElementType.Int64, [], BitConverter.GetBytes(n));
    }

    [Fact]
    public void RefusesSortersMixedTypesAndOptionsItCannotRepresent()
    {
        var search = AtenOperations.Resolve("searchsorted", "Tensor")!;
        var bucket = AtenOperations.Resolve("bucketize", "Tensor")!;
        var sorter = new TensorSpec(ScalarType.Int64, [2, 3]);
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(search, [Sorted, Queries, sorter], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.BindCall(search, [Sorted, Queries],
            new(new AtenFlag("out_int32", true))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(search, [Sorted, Queries],
            new(new AtenFlag("right", true), new AtenText("side", "left"))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(search, [Sorted, Queries],
            new(new AtenText("side", "middle"))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(bucket, [Queries, Sorted], new()));
        Assert.Throws<InvalidDataException>(() => new InsertionLayout(sorter, Queries));
        Assert.Throws<InvalidDataException>(() => new InsertionLayout(Sorted, new(ScalarType.Float32, [])));
        Assert.Throws<InvalidDataException>(() => new InsertionLayout(Sorted, new(ScalarType.Float32, [1, 2])));
    }

    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
