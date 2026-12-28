using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class CpuKernelTests
{
    private static readonly OperationKind[] Kinds =
    [
        OperationKind.Identity, OperationKind.Abs, OperationKind.Neg, OperationKind.Ceil, OperationKind.Floor,
        OperationKind.Round, OperationKind.Trunc, OperationKind.Sqrt, OperationKind.Reciprocal, OperationKind.Add,
        OperationKind.Sub, OperationKind.Mul, OperationKind.Div
    ];

    private static (Region Program, byte[][] Inputs) Case(OperationKind kind, int size)
    {
        var input = new TensorSpec(ScalarType.Float32, [size]);
        var op = new TensorOperation(kind);
        var region = new Region(Enumerable.Repeat(input, op.Arity).ToArray(),
            [new(op, [.. Enumerable.Range(0, op.Arity)])], [op.Arity], 48 << 20);
        byte[][] data = new byte[op.Arity][];
        for (int port = 0; port < data.Length; ++port)
        {
            data[port] = new byte[input.Bytes];
            var span = MemoryMarshal.Cast<byte, float>(data[port].AsSpan());
            for (int i = 0; i < span.Length; ++i)
            {
                float value = ((i * 13 + 19 * port) % 491 + 1) / 31f;
                span[i] = kind switch
                {
                    OperationKind.Asin or OperationKind.Acos or OperationKind.Atanh => (value - 8) / 8,
                    OperationKind.Acosh => 1 + value,
                    OperationKind.Pow => (value - 8) / 3 + (port == 0 ? 3f : 0f),
                    _ => value
                };
            }
        }
        return (region, data);
    }

    private static float Scalar(OperationKind kind, float x, float y) => kind switch
    {
        OperationKind.Identity => x, OperationKind.Abs => MathF.Abs(x), OperationKind.Neg => -x,
        OperationKind.Ceil => MathF.Ceiling(x), OperationKind.Floor => MathF.Floor(x),
        OperationKind.Round => MathF.Round(x), OperationKind.Trunc => MathF.Truncate(x),
        OperationKind.Sqrt => MathF.Sqrt(x), OperationKind.Reciprocal => 1f / x,
        OperationKind.Add => x + y, OperationKind.Sub => x - y, OperationKind.Mul => x * y,
        OperationKind.Div => x / y,
        OperationKind.Acos => MathF.Acos(x),
        OperationKind.Acosh => MathF.Acosh(x),
        OperationKind.Asin => MathF.Asin(x),
        OperationKind.Asinh => MathF.Asinh(x),
        OperationKind.Atan => MathF.Atan(x),
        OperationKind.Atanh => MathF.Atanh(x),
        OperationKind.Cos => MathF.Cos(x),
        OperationKind.Cosh => MathF.Cosh(x),
        OperationKind.Exp => MathF.Exp(x),
        OperationKind.Log => MathF.Log(x),
        OperationKind.Log2 => MathF.Log2(x),
        OperationKind.Log10 => MathF.Log10(x),
        OperationKind.Sin => MathF.Sin(x),
        OperationKind.Sinh => MathF.Sinh(x),
        OperationKind.Tan => MathF.Tan(x),
        OperationKind.Tanh => MathF.Tanh(x),
        OperationKind.Sigmoid => 1f / (1f + MathF.Exp(-x)),
        OperationKind.Rsqrt => 1f / MathF.Sqrt(x),
        OperationKind.Relu => MathF.Max(0f, x),
        OperationKind.Pow => MathF.Pow(x, y),
        OperationKind.Frac => x - MathF.Truncate(x),
        OperationKind.Deg2Rad => x * (float)(Math.PI / 180),
        OperationKind.Rad2Deg => x * (float)(180 / Math.PI),
        OperationKind.Log1P => MathF.Abs(x) < 1e-8f ? x : (float)Math.Log(1d + x),
        OperationKind.ExpM1 => MathF.Abs(x) < 1e-8f ? x : (float)(Math.Exp(x) - 1d),
        OperationKind.LogSigmoidBuffer => MathF.Exp(-MathF.Abs(x)),
        OperationKind.FMin => float.MinNumber(x, y),
        OperationKind.FMax => float.MaxNumber(x, y),
        OperationKind.Hypot => float.Hypot(x, y),
        OperationKind.AddRelu => Math.Clamp(x + y, 0f, float.MaxValue),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Fact]
    public void ScalarAndVectorPathsAgreeIncludingTailsAndSignedZeros()
    {
        float[] edges = [0f, -0f, float.Epsilon, -float.Epsilon, 0.5f, -0.5f, 1.5f, -2.5f, float.NaN,
            float.PositiveInfinity, float.NegativeInfinity, 1f, -3f, float.MaxValue, float.MinValue, 0.1234567f];
        var cpu = OrtRegionBackend.Cpu(1);
        foreach (var kind in Kinds)
        foreach (int size in new[] { 1, 3, 4, 5, 7, 8, 9, 15, 16, 17, 127, 16383, 16384, 16385 })
        {
            var (program, inputs) = Case(kind, size);
            for (int port = 0; port < inputs.Length; ++port)
            {
                var values = MemoryMarshal.Cast<byte, float>(inputs[port].AsSpan());
                for (int i = 0; i < size; ++i) values[i] = edges[(i + 5 * port) % edges.Length];
            }
            var engine = cpu.Bind(program);
            Assert.Equal(new ExecutionTarget(Processor.Cpu, "ManagedCpu"), engine.Target);
            using var executable = engine.Compile(program, default);
            Assert.Null(executable.ObservedTarget);
            var result = Assert.Single(executable.Run(inputs, default));
            Assert.Equal(engine.Target, executable.ObservedTarget);
            var actual = MemoryMarshal.Cast<byte, float>(result.AsSpan());
            for (int i = 0; i < size; ++i)
            {
                float expected = Scalar(kind, edges[i % edges.Length], edges[(i + 5) % edges.Length]);
                if (float.IsNaN(expected) ? !float.IsNaN(actual[i]) :
                    BitConverter.SingleToUInt32Bits(actual[i]) != BitConverter.SingleToUInt32Bits(expected))
                    Assert.Fail($"{kind} at index {i} of {size}: {actual[i]:R} instead of {expected:R}.");
            }
            Assert.Throws<OperationCanceledException>(() => executable.Run(inputs, new CancellationToken(true)));
            Assert.Null(executable.ObservedTarget);
            Assert.Throws<InvalidDataException>(() => executable.Run([[]], default));
            executable.Dispose();
            Assert.Throws<ObjectDisposedException>(() => executable.Run(inputs, default));
        }
    }

    [Fact]
    public void RowsUseTheDenseKernelAndLargeProgramsKeepTheNativeProvider()
    {
        var cpu = OrtRegionBackend.Cpu(1);
        var graph = new Region([new(ScalarType.Float32, [3, 2]), new(ScalarType.Float32, [2])],
            [new(new TensorOperation(OperationKind.Add), [0, 1])], [2], 1024);
        Assert.Equal("ManagedCpu", cpu.Bind(graph).Target.Provider);
        var (threshold, _) = Case(OperationKind.Add, 512 * 1024);
        Assert.Equal("ManagedCpu", cpu.Bind(threshold).Target.Provider);
        var (large, _) = Case(OperationKind.Add, 512 * 1024 + 1);
        Assert.Same(cpu, cpu.Bind(large));
        var result = RegionRuntime.ManagedOnly.Execute(graph, [new byte[24], new byte[8]], default, default);
        Assert.Equal(new byte[24], Assert.Single(result.Tensors));
    }

    [Fact]
    public void AManagedExpressionCanFollowAnAcceleratedRegionWithoutReplayingIt()
    {
        var square = new TensorSpec(ScalarType.Float32, [2, 2]);
        var program = new Region([square, square],
            [new(new TensorOperation(OperationKind.MatMul), [0, 1]),
             new(new SpecialArithmetic(OperationKind.CopySign), [2, 1]),
             new(new TensorOperation(OperationKind.Neg), [3])], [2, 4], 1 << 20);
        var x = MemoryMarshal.AsBytes(new float[] { 1, 2, 3, 4 }.AsSpan()).ToArray();
        var y = MemoryMarshal.AsBytes(new float[] { -1, 1, 1, -2 }.AsSpan()).ToArray();
        var cpu = OrtRegionBackend.Cpu(1);
        var actual = new RegionRuntime([cpu]).Execute(program, [x, y], default, default);
        Assert.Equal("ManagedCpu+ORT", actual.ObservedTarget.Provider);
        Assert.Equal(new float[] { 1, -3, 1, -5 }, MemoryMarshal.Cast<byte, float>(actual.Tensors[0].AsSpan()).ToArray());
        Assert.Equal(new float[] { 1, -3, -1, 5 }, MemoryMarshal.Cast<byte, float>(actual.Tensors[1].AsSpan()).ToArray());
        Assert.Throws<NotSupportedException>(() => new RegionRuntime([cpu])
            .Execute(program, [x, y], new(Processor.Gpu, true), default));
        Assert.Throws<NotSupportedException>(() => RegionRuntime.ManagedOnly.Execute(program, [x, y], default, default));
        var planner = new RegionPlanner([new(cpu, 1 << 20, slice => new RegionCost(slice.Steps.Length, 0, 0, 0, 0, 0))]);
        var planned = planner.Execute(program, [x, y], default, default);
        Assert.Equal(actual.Tensors[1], planned.Tensors[1]);
    }
}
