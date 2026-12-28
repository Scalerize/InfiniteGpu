using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class PolynomialTests(ITestOutputHelper log)
{
    public static TheoryData<PolynomialFamily> Families =>
        new(Enum.GetValues<PolynomialFamily>());

    [Theory, MemberData(nameof(Families))]
    public void ScalarAndBroadcastDegreesAgreeWithClosedForms(PolynomialFamily family)
    {
        var polynomial = new OrthogonalPolynomial(family);
        float[] x = polynomial.Shifted ? [0, .125f, .25f, .5f, .625f, .75f, 1] :
            [-1, -.75f, -.5f, 0, .25f, .5f, 1];
        var arg = new TensorSpec(ScalarType.Float32, [x.Length, 1]);
        var degrees = new TensorSpec(ScalarType.Float32, [9]);
        var cpu = OrtRegionBackend.Cpu(1);
        var runtime = new RegionRuntime([cpu]);
        float[] all = [0, 1, 2, 3, 4, 5, 6, 7, 8];
        byte[][] data = [Bytes(x), Bytes(all)];
        var region = Build(polynomial, 1 << 20);
        var output = runtime.Execute(region, data, default, default);
        Verify(Assert.Single(output.Tensors), all);
        VerifyCost(region);
        var compiled = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, compiled);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(compiled, default));
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } adapter)
        {
            var backend = OrtRegionBackend.DirectML(int.Parse(adapter, System.Globalization.CultureInfo.InvariantCulture));
            ExecutionPolicy policy = new(Processor.Gpu, true);
            var calibration = RegionCalibration.Measure([new(backend, 16 << 20)], policy, default, region);
            Assert.Equal(2, calibration.Measurements.Length);
            if (calibration.Measurements.All(p => p.Supported))
            {
                var result = calibration.CreatePlanner().Execute(region, data, policy, default);
                Assert.Equal(backend.Target, result.Target);
                Verify(Assert.Single(result.Tensors), all);
                log.WriteLine("{0} · 63 values on strict DirectML.", family);
            }
            else log.WriteLine("{0} excluded by strict GPU probes.", family);
        }
        for (int degree = 0; degree <= 8; ++degree)
        {
            var scalar = Build(new(family, degree), 1 << 20);
            VerifyCost(scalar);
            Verify(Assert.Single(runtime.Execute(scalar, [data[0]], default, default).Tensors), [degree]);
        }
        log.WriteLine("{0} · 126 values compared with closed forms on CPU.", family);

        Region Build(OrthogonalPolynomial op, long budget) =>
            op.Degree == null ? new([arg, degrees], [new(op, [0, 1])], [2], budget) :
                new([arg], [new(op, [0])], [1], budget);

        void VerifyCost(Region program)
        {
            var op = (OrthogonalPolynomial)program.Steps[0].Operation;
            var graph = ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default)).Graph;
            int count = program.Values[^1].Bytes / sizeof(float);
            long intermediates = graph.Node.Sum(n => n.OpType switch
            {
                "Shape" => 2 * sizeof(long),
                "Equal" => count,
                _ => count * sizeof(float)
            });
            long size = program.Values.Take(program.InputCount).Sum(s => s.Bytes) +
                graph.Initializer.Count * sizeof(float) + intermediates;
            Assert.Equal(size, program.TensorBytes);
            Assert.Equal(op.Degree == 0 ? 2 + count : graph.Node.Count * count, RegionWork.Estimate(program));
            Assert.Throws<InvalidDataException>(() => Build(op, size - 1));
        }

        void Verify(byte[] result, float[] orders)
        {
            var observed = MemoryMarshal.Cast<byte, float>(result);
            Assert.Equal(x.Length * orders.Length, observed.Length);
            for (int i = 0; i < observed.Length; i++)
            {
                int n = (int)orders[i % orders.Length];
                double z = x[i / orders.Length];
                double expected = Evaluate(polynomial.Basis, polynomial.Shifted ? 2 * z - 1 : z, n);
                Assert.True(Math.Abs(observed[i] - expected) <= 1e-5 * Math.Max(1, Math.Abs(expected)),
                    $"{family}({z},{n}) expected {expected}, got {observed[i]}.");
            }
        }
    }

    [Fact]
    public void RejectUnverifiedAndInvalidDegreesBeforeExecutionOrTransfer()
    {
        var input = new TensorSpec(ScalarType.Float32, [2]);
        var op = new OrthogonalPolynomial(PolynomialFamily.Legendre);
        var region = new Region([input, input], [new(op, [0, 1])], [2], 8192);
        var schema = AtenOperations.Resolve("special_legendre_polynomial_p", "n_scalar")!;
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        foreach (float n in new float[] { -1, .25f, 8.5f, 9, float.MaxValue, float.PositiveInfinity, float.NaN })
        {
            byte[][] data = [Bytes([1, 2]), Bytes([4, n])];
            Assert.Throws<InvalidDataException>(() => region.ValidateIndexedInputs(data, default));
            Assert.Throws<InvalidDataException>(() => session.Run(data, default));
            Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, [input], new(new AtenNumber("n", n))));
        }
        Assert.Throws<InvalidDataException>(() => new OrthogonalPolynomial(PolynomialFamily.Legendre, -1));
        Assert.Throws<InvalidDataException>(() => new OrthogonalPolynomial(PolynomialFamily.Legendre, 9));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [input, new(ScalarType.Int64, [2])]));
        Assert.Throws<NotSupportedException>(() => new Region([input],
            [new(new TensorOperation(OperationKind.Abs), [0]), new(op, [0, 1])], [2], 8192));
        Assert.Throws<OperationCanceledException>(() =>
            region.ValidateIndexedInputs([Bytes([1, 2]), Bytes([1, 2])], new CancellationToken(true)));
    }

    // Independent finite sums check the recurrence against closed forms.
    private static double Evaluate(PolynomialFamily family, double x, int n)
    {
        static double Fact(int a)
        {
            double result = 1;
            for (int i = 2; i <= a; i++) result *= i;
            return result;
        }
        static double Choose(int a, int b) => Fact(a) / (Fact(b) * Fact(a - b));
        double Chebyshev(int degree, int offset)
        {
            double sum = 0;
            for (int i = 0; 2 * i <= degree; i++)
                sum += Choose(degree + offset, 2 * i + offset) * Math.Pow(x * x - 1, i) * Math.Pow(x, degree - 2 * i);
            return sum;
        }
        return family switch
        {
            PolynomialFamily.ChebyshevT => Chebyshev(n, 0),
            PolynomialFamily.ChebyshevU => Chebyshev(n, 1),
            PolynomialFamily.ChebyshevV => Chebyshev(n, 1) - Chebyshev(n - 1, 1),
            PolynomialFamily.ChebyshevW => Chebyshev(n, 1) + Chebyshev(n - 1, 1),
            PolynomialFamily.Legendre => Enumerable.Range(0, n + 1).Sum(k =>
                Math.Pow(Choose(n, k), 2) * Math.Pow((x - 1) / 2, n - k) * Math.Pow((x + 1) / 2, k)),
            PolynomialFamily.Laguerre => Enumerable.Range(0, n + 1).Sum(k =>
                Math.Pow(-x, k) * Choose(n, k) / Fact(k)),
            PolynomialFamily.HermiteH => Enumerable.Range(0, n / 2 + 1).Sum(k =>
                Fact(n) * Math.Pow(-1, k) * Math.Pow(2 * x, n - 2 * k) / Fact(k) / Fact(n - 2 * k)),
            PolynomialFamily.HermiteHe => Enumerable.Range(0, n / 2 + 1).Sum(k =>
                Fact(n) * Math.Pow(-.5, k) * Math.Pow(x, n - 2 * k) / Fact(k) / Fact(n - 2 * k)),
            _ => throw new ArgumentOutOfRangeException(nameof(family))
        };
    }

    private static byte[] Bytes(float[] numbers) => MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray();
}
