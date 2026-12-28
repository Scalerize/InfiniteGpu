using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class CpuKernelTests
{
    // Optional measurement on the same buffers as the parity test. Deliberately keep hardware timings
    // out of assertions. Cold measurements include compilation; warmed calls retain both executables.
    private static void Measure(string path)
    {
        var errors = new List<string>();
        using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        output.WriteLine("Operation,Elements,Runtime,Architecture,Vector128,Vector256,Vector512,Avx512F,AdvSimd," +
            "ColdOrtUs,ColdManagedUs,WarmOrtUs,WarmManagedUs,ScalarUs,PrimitivesUs,ManagedBytes,PrimitiveBytes,OrtBytes");
        foreach (var kind in Kinds.Concat(MathKinds))
        foreach (int count in new[] { 31, 1024, 16387, 65537, 524289 })
        {
            try
            {
                MeasureCase(kind, count, output);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                errors.Add($"{kind}[{count}] {ex.Message}");
            }
        }
        Assert.Empty(errors);
    }

    private static void MeasureCase(OperationKind kind, int count, TextWriter output)
    {
        var cpu = OrtRegionBackend.Cpu(1);
        var (program, data) = Case(kind, count);
        // Measure both implementations independently of the size threshold being evaluated.
        var selected = ManagedCpu.Resolve(cpu, program, allowVectors: true);
        Assert.Equal("ManagedCpu", selected.Target.Provider);
        var scratch = new byte[program.Values[^1].Bytes];
        var scalar = new byte[scratch.Length];
        void Baseline()
        {
            var a = MemoryMarshal.Cast<byte, float>(data[0].AsSpan());
            var b = MemoryMarshal.Cast<byte, float>(data[^1].AsSpan());
            var result = MemoryMarshal.Cast<byte, float>(scalar.AsSpan());
            switch (kind)
            {
                case OperationKind.Identity: for (int i = 0; i < result.Length; ++i) result[i] = a[i]; break;
                case OperationKind.Abs: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Abs(a[i]); break;
                case OperationKind.Neg: for (int i = 0; i < result.Length; ++i) result[i] = -a[i]; break;
                case OperationKind.Ceil: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Ceiling(a[i]); break;
                case OperationKind.Floor: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Floor(a[i]); break;
                case OperationKind.Round: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Round(a[i]); break;
                case OperationKind.Trunc: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Truncate(a[i]); break;
                case OperationKind.Sqrt: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Sqrt(a[i]); break;
                case OperationKind.Reciprocal: for (int i = 0; i < result.Length; ++i) result[i] = 1f / a[i]; break;
                case OperationKind.Add: for (int i = 0; i < result.Length; ++i) result[i] = a[i] + b[i]; break;
                case OperationKind.Sub: for (int i = 0; i < result.Length; ++i) result[i] = a[i] - b[i]; break;
                case OperationKind.Mul: for (int i = 0; i < result.Length; ++i) result[i] = a[i] * b[i]; break;
                case OperationKind.Div: for (int i = 0; i < result.Length; ++i) result[i] = a[i] / b[i]; break;
            case OperationKind.Acos: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Acos(a[i]); break;
            case OperationKind.Acosh: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Acosh(a[i]); break;
            case OperationKind.Asin: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Asin(a[i]); break;
            case OperationKind.Asinh: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Asinh(a[i]); break;
            case OperationKind.Atan: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Atan(a[i]); break;
            case OperationKind.Atanh: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Atanh(a[i]); break;
            case OperationKind.Cos: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Cos(a[i]); break;
            case OperationKind.Cosh: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Cosh(a[i]); break;
            case OperationKind.Exp: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Exp(a[i]); break;
            case OperationKind.Log: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Log(a[i]); break;
            case OperationKind.Log2: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Log2(a[i]); break;
            case OperationKind.Log10: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Log10(a[i]); break;
            case OperationKind.Sin: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Sin(a[i]); break;
            case OperationKind.Sinh: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Sinh(a[i]); break;
            case OperationKind.Tan: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Tan(a[i]); break;
            case OperationKind.Tanh: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Tanh(a[i]); break;
            case OperationKind.Sigmoid: for (int i = 0; i < result.Length; ++i) result[i] = 1f / (1f + MathF.Exp(-a[i])); break;
            case OperationKind.Rsqrt: for (int i = 0; i < result.Length; ++i) result[i] = 1f / MathF.Sqrt(a[i]); break;
            case OperationKind.Relu: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Max(0f, a[i]); break;
            case OperationKind.Pow: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Pow(a[i], b[i]); break;
                case OperationKind.Frac: for (int i = 0; i < result.Length; ++i) result[i] = a[i] - MathF.Truncate(a[i]); break;
                case OperationKind.Deg2Rad: for (int i = 0; i < result.Length; ++i) result[i] = a[i] * (float)(Math.PI / 180); break;
                case OperationKind.Rad2Deg: for (int i = 0; i < result.Length; ++i) result[i] = a[i] * (float)(180 / Math.PI); break;
                case OperationKind.Log1P: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Abs(a[i]) < 1e-8f ? a[i] : (float)Math.Log(1d + a[i]); break;
                case OperationKind.ExpM1: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Abs(a[i]) < 1e-8f ? a[i] : (float)(Math.Exp(a[i]) - 1d); break;
                case OperationKind.LogSigmoidBuffer: for (int i = 0; i < result.Length; ++i) result[i] = MathF.Exp(-MathF.Abs(a[i])); break;
                case OperationKind.FMin: for (int i = 0; i < result.Length; ++i) result[i] = float.MinNumber(a[i], b[i]); break;
                case OperationKind.FMax: for (int i = 0; i < result.Length; ++i) result[i] = float.MaxNumber(a[i], b[i]); break;
                case OperationKind.Hypot: for (int i = 0; i < result.Length; ++i) result[i] = float.Hypot(a[i], b[i]); break;
                case OperationKind.AddRelu: for (int i = 0; i < result.Length; ++i) result[i] = Math.Clamp(a[i] + b[i], 0f, float.MaxValue); break;
                default: throw new InvalidOperationException();
            }
        }
        void Kernel() => CpuVectors.Run(kind, data[0], data.Length == 2 ? data[1] : default, scratch, default);
        void First(IRegionBackend backend)
        {
            using var fresh = backend.Compile(program, default);
            _ = fresh.Run(data, default);
        }
        using var ort = cpu.Compile(program, default);
        using var vector = selected.Compile(program, default);
        var reference = Assert.Single(ort.Run(data, default));
        VerifyNear(kind, reference, Assert.Single(vector.Run(data, default)));
        Baseline();
        Kernel();
        VerifyNear(kind, reference, scalar);
        VerifyNear(kind, reference, scratch);
        ReportCpuTimes(kind.ToString(), count, output, [() => First(cpu), () => First(selected), () => ort.Run(data, default),
            () => vector.Run(data, default), Baseline, Kernel]);
    }

    private static void ReportCpuTimes(string operation, int count, TextWriter output, Action[] actions)
    {
        const int rounds = 17;
        var ticks = actions.Select(_ => new double[rounds]).ToArray();
        var allocations = actions.Select(_ => new long[rounds]).ToArray();
        for (int round = -3; round < rounds; ++round)
        for (int k = 0; k < actions.Length; ++k)
        {
            int i = (round & 1) == 0 ? k : actions.Length - k - 1;
            int repeats = i < 2 ? 1 : Math.Clamp(32768 / count, 1, 32);
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int repeat = 0; repeat < repeats; ++repeat) actions[i]();
            long elapsed = Stopwatch.GetTimestamp() - start;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (round < 0) continue;
            ticks[i][round] = (double)elapsed / repeats;
            allocations[i][round] = bytes / repeats;
        }
        static T Median<T>(T[] samples)
        {
            Array.Sort(samples);
            return samples[samples.Length / 2];
        }
        string Timing(double[] values) => (1e6 * Median(values) / Stopwatch.Frequency)
            .ToString("F3", CultureInfo.InvariantCulture);
        output.WriteLine(string.Join(',', operation, count, Environment.Version, RuntimeInformation.ProcessArchitecture,
            Vector128.IsHardwareAccelerated, Vector256.IsHardwareAccelerated, Vector512.IsHardwareAccelerated,
            Avx512F.IsSupported, AdvSimd.IsSupported, string.Join(',', ticks.Select(Timing)),
            Median(allocations[3]), Median(allocations[5]), Median(allocations[2])));
    }
}
