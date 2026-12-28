using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class BooleanConversionTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void TruthUsesTheWholeValueAndPreservesShape(bool floating, bool like)
    {
        float[] fractions = [0f, -0f, 0.125f, -0.75f, -7, 256, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        long[] integers = [0, 0, 1, -1, 256, 1L << 32, -(1L << 32), long.MinValue, long.MaxValue];
        byte[] source = floating ? MemoryMarshal.AsBytes(fractions.AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(integers.AsSpan()).ToArray();
        byte[] expected = [0, 0, 1, 1, 1, 1, 1, 1, 1];
        var input = new TensorSpec(floating ? ScalarType.Float32 : ScalarType.Int64, [3, 3]);
        TensorSpec[] slots = like ? [input, new(ScalarType.Bool, [1])] : [input];
        var conversion = new TensorConversion(like ? null : ScalarType.Bool);
        byte[][] data = like ? [source, [0]] : [source];
        int peak = data.Sum(x => x.Length) + expected.Length * 2 + (floating ? sizeof(float) : sizeof(long));
        Region Program(int bytes) => new(slots, [new(conversion, like ? [0, 1] : [0])], [slots.Length], bytes);
        var region = Program(peak);
        var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(region, default)).Graph;
        Assert.Equal(new[] { "Equal", "Not" }, graph.Node.Select(n => n.OpType));
        Assert.Equal((int)input.Type, Assert.Single(graph.Initializer).DataType);
        Assert.Throws<InvalidDataException>(() => Program(peak - 1));
        foreach (var backend in RegionBackends.ForTests())
        {
            ICompiledRegion executable;
            try { executable = backend.Compile(region, default); }
            catch (RegionUnavailableException) when (backend.Target.Processor != Processor.Cpu) { continue; }
            using (executable)
            {
                var result = Assert.Single(executable.Run(data, default));
                Assert.Equal(backend.Target, executable.ObservedTarget);
                Assert.Equal(expected, result);
            }
        }
    }
}
