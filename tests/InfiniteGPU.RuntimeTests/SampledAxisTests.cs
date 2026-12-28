using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SampledAxisTests
{
    [Theory]
    [InlineData(1, 0f, 35f)]
    [InlineData(2, 0f, 1f)]
    [InlineData(7, 9.5f, -1.25f)]
    [InlineData(128, -1.25f, 3.25f)]
    [InlineData(301, -.125f, -4.25f)]
    public void ScalarEndpointsWorkForBothDirectionsAndTheSingleton(int count, float left, float right)
    {
        foreach (bool power in new[] {false, true})
        {
            var op = new SampledAxis(power ? OperationKind.LogSpace : OperationKind.LinearSpace, count, power ? 2 : 1);
            long budget = op.Workspace + sizeof(float) * (count + 2);
            Region Build(long bytes) => new([new(ScalarType.Float32, []), new(ScalarType.Float32, [])],
                [new(op, [0, 1])], [2], bytes);
            Assert.Throws<InvalidDataException>(() => Build(budget - 1));
            var region = Build(budget);
            var outcome = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region,
                [BitConverter.GetBytes(left), BitConverter.GetBytes(right)], default, default);
            var actual = MemoryMarshal.Cast<byte, float>(Assert.Single(outcome.Tensors));
            Assert.Equal(count, actual.Length);
            for (int i = 0; i < count; ++i)
            {
                double position = count == 1 ? left : left + ((double)right - left) * i / (count - 1);
                double expected = power ? Math.Pow(2, position) : position;
                Assert.InRange(Math.Abs(actual[i] - expected), 0, 1e-6 * Math.Max(1, Math.Abs(expected)));
            }
        }
    }

    [Fact]
    public void TriangularIndicesUseAStrictPreallocationLimitAndKeepSignedOffset()
    {
        static long[] Materialize(bool upper, long rows, long columns, long offset)
        {
            var schema = AtenOperations.Resolve(upper ? "triu_indices" : "tril_indices", "")!;
            var call = AtenOperations.BindCall(schema, [], new(new AtenInteger("row", rows),
                new AtenInteger("col", columns), new AtenInteger("offset", offset)));
            var literal = Assert.IsType<TensorLiteral>(call.Operation);
            return MemoryMarshal.Cast<byte, long>(literal.Data.AsSpan()).ToArray();
        }
        Assert.Equal([0L, 0, 1, 1, 1, 0, 1, 0, 1, 2], Materialize(false, 2, 4, 1));
        Assert.Equal([0L, 0, 1, 1, 2, 2], Materialize(true, 2, 3, 1));
        Assert.Equal([1L, 2, 2, 0, 0, 1], Materialize(false, 3, 2, -1));
        Assert.Equal([int.MaxValue - 1L, 0], Materialize(false, int.MaxValue, 1, 1L - int.MaxValue));
        Assert.Throws<NotSupportedException>(() => Materialize(false, int.MaxValue, int.MaxValue, long.MaxValue));
        Assert.Throws<NotSupportedException>(() => Materialize(true, 10, 10, 12));
        Assert.Throws<InvalidDataException>(() => Materialize(false, 0, 4, -1));
        Assert.Throws<InvalidDataException>(() => new SampledAxis(OperationKind.LinearSpace, 16_777_217));
    }

    [Fact]
    public void PrivateFactoriesCannotChangeTheDestinationDtypeOrItsShape()
    {
        static FxRegion Sample(long count, ScalarType type)
        {
            var destination = new FxAtenCall("zeros", "", [], new(new AtenIntegers("size", [count]), new AtenType("dtype", type)));
            var source = new FxAtenCall("linspace", "out", [0], new(new AtenInteger("start", 1),
                new AtenInteger("end", 3), new AtenInteger("steps", 3)));
            return new(0, 0, [new(FxOp.Aten, -1, Call: destination), new(FxOp.Aten, 0, Call: source),
                new(FxOp.Aten, 1, Call: new("clone", "", [1], new()))], [2]);
        }

        static FxBinding Bind(FxRegion region) => FxBinding.ForExecution(region, [], 4096, false, default);
        Assert.IsType<SampledAxis>(Bind(Sample(3, ScalarType.Float32)).Program.Steps[0].Operation);
        Assert.Throws<NotSupportedException>(() => Bind(Sample(3, ScalarType.Int64)));
        Assert.Throws<NotSupportedException>(() => Bind(Sample(2, ScalarType.Float32)));
        Assert.Throws<NotSupportedException>(() => Bind(Sample(3, ScalarType.Float32) with { Outputs = [0, 2] }));
    }
}
