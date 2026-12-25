using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.HubTests;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

/// <summary>Compare the real adapter graph with a native dense projection from independently
/// generated GGML coefficients. Include the last, partial tile in both directions.</summary>
internal static class GgmlTraining
{
    private const int Columns = 1024;
    private const int Rows = PipelinePlanner.ConversionBufferBytes / sizeof(float) / Columns + 3;

    internal static void Run(CancellationToken ct)
    {
        VerifyRounding();
        VerifyInterruptedRead();
        foreach (var type in Enum.GetValues<GgmlType>().Where(t => GgmlBlock.For(t).Elements > 1))
        {
            string file = Path.GetTempFileName();
            try { Verify(type, file, ct); }
            finally { File.Delete(file); }
        }
    }

    private static void VerifyInterruptedRead()
    {
        long baseline = Tensor.TotalCount;
        foreach (bool transposed in new[] { false, true })
        {
            using var scope = NewDisposeScope();
            using var cancellation = new CancellationTokenSource();
            using var source = new InterruptedRows(cancellation);
            var frozen = new FrozenMatrix(source, transposed, new() { Cancellation = cancellation.Token });
            var input = ones(4, source.Columns, requires_grad: true);
            try { _ = frozen.Project(input, null, cancellation.Token, null, null); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token) { continue; }
            throw new InvalidDataException("A cancelled matrix read returned a projection.");
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("Leaked a cancelled projection.");
    }

    private sealed class InterruptedRows(CancellationTokenSource source) : IMatrixRows
    {
        public int Rows => 32;
        public int Columns => 32;
        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
        {
            source.Cancel();
            cancellation.ThrowIfCancellationRequested();
        }
        public void Dispose() { }
    }

    private static void VerifyRounding()
    {
        using var scope = NewDisposeScope();
        // Include both sides of every tie, with a final incomplete vector.
        var bits = new uint[3 * 65536 + 3];
        for (int i = 0; i < bits.Length; i++)
            bits[i] = unchecked((uint)(i / 3 << 16)) | (uint)(0x7fff + i % 3);
        var input = tensor(MemoryMarshal.Cast<uint, float>(bits).ToArray());
        var expected = input.to_type(ScalarType.BFloat16).to_type(ScalarType.Float32);
        FrozenMatrix.RoundBFloat16(MemoryMarshal.AsBytes(bits.AsSpan()));
        var native = MemoryMarshal.Cast<byte, uint>(expected.bytes);
        for (int i = 0; i < bits.Length; ++i)
        {
            if (bits[i] == native[i] || float.IsNaN(BitConverter.UInt32BitsToSingle(bits[i])) &&
                float.IsNaN(BitConverter.UInt32BitsToSingle(native[i]))) continue;
            throw new ArithmeticException($"BF16 rounding differs at position {i}.");
        }
    }

    private static void Verify(GgmlType type, string file, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var random = new Random(341);
        var block = GgmlBlock.For(type);
        int stride = checked((int)block.RowBytes(Columns));
        var packed = new byte[Rows * stride];
        var original = new float[Rows * Columns];
        for (int i = 0; i < original.Length / block.Elements; ++i)
            GgmlFixture.Pack(type, random, packed.AsSpan(i * block.Bytes, block.Bytes),
                original.AsSpan(i * block.Elements, block.Elements));
        File.WriteAllBytes(file, packed);
        var slice = new WeightSlice("test", file, 0, packed.Length, "U8", [Rows, stride]);
        using var reader = new GgufMatrixRows(slice, type);
        using var small = new GgufMatrixRows(slice with { Length = 97 * stride, Dimensions = [97, stride] }, type);
        var values = tensor(original).reshape(Rows, Columns);
        foreach (var precision in new[] { ScalarType.Float32, ScalarType.BFloat16 })
        {
            var weights = values.to_type(precision);
            var errors = new Differences();
            Check(reader, weights, false, errors, ct);
            Check(reader, weights.t(), true, errors, ct);
            Check(small, weights.narrow(0, 0, 97), false, errors, ct);
            Console.WriteLine(JsonSerializer.Serialize(new { type = type.ToString(), precision = precision.ToString(), errors }));
            errors.Validate(precision);
        }
    }

    private static void Check(IMatrixRows rows, Tensor dense, bool transpose, Differences errors, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var cancellation = new FrozenMatrix.GradientStep { Cancellation = ct };
        var frozen = new FrozenMatrix(rows, transpose, cancellation);
        int width = (int)dense.size(1), height = (int)dense.size(0);
        using var exact = new AdapterSet(4, CPU);
        using var tiled = new AdapterSet(4, CPU);
        var targetLayer = new AdapterTarget("q_proj", width, height);
        var left = exact.Create(targetLayer, 0);
        var right = tiled.Create(targetLayer, 0);
        var bias = randn(height).mul_(.05).to_type(dense.dtype);
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            int batch = i == 0 ? 1 : 7;
            var input = randn(batch, width).mul_(1 / Math.Sqrt(width)).to_type(dense.dtype);
            var reference = input.detach().requires_grad_(true);
            var candidate = input.detach().requires_grad_(true);
            var y = F.linear(reference, dense, bias) + left.Forward(reference.to_type(ScalarType.Float32), dense.dtype);
            var result = frozen.Project(candidate, bias, ct, null, null) +
                right.Forward(candidate.to_type(ScalarType.Float32), dense.dtype);
            var target = randn(batch, height);
            y.backward([Derivative(y, target)]);
            result.backward([Derivative(result, target)]);
            errors.Output = Math.Max(errors.Output, Relative(result, y));
            errors.InputGradient = Math.Max(errors.InputGradient, Relative(candidate.grad!, reference.grad!));
            errors.AdapterGradient = Math.Max(errors.AdapterGradient,
                Math.Max(Relative(right.A.grad!, left.A.grad!), Relative(right.B.grad!, left.B.grad!)));
            if (dense.grad is not null || bias.grad is not null) throw new InvalidOperationException("Trainable base.");
            exact.CheckGradients();
            tiled.CheckGradients();
            exact.Apply(.003);
            tiled.Apply(.003);
            errors.Weights = Math.Max(errors.Weights, Math.Max((right.A - left.A).abs().max().item<float>(),
                (right.B - left.B).abs().max().item<float>()));
            exact.Clear();
            tiled.Clear();
        }
        // A later backward can be cancelled by a different request. It must not throw
        // through a native callback or leave a partial gradient on the input tensor.
        var interrupted = ones(1, width, dtype: dense.dtype, requires_grad: true);
        var pending = frozen.Project(interrupted, bias, ct, null, null);
        cancellation.Cancellation = new CancellationToken(true);
        pending.sum().backward();
        if (interrupted.grad is not null) throw new InvalidOperationException("Cancelled input gradient.");
    }

    private static Tensor Derivative(Tensor output, Tensor target) =>
        (output.detach().to_type(ScalarType.Float32) - target).div_(output.numel()).to_type(output.dtype);

    private static double Relative(Tensor actual, Tensor expected)
    {
        var reference = expected.to_type(ScalarType.Float32);
        var error = actual.to_type(ScalarType.Float32) - reference;
        return error.norm().item<float>() / Math.Max(1e-10, reference.norm().item<float>());
    }

    private sealed class Differences
    {
        public double Output { get; set; }
        public double InputGradient { get; set; }
        public double AdapterGradient { get; set; }
        public double Weights { get; set; }

        public void Validate(ScalarType precision)
        {
            double tolerance = precision == ScalarType.Float32 ? 1e-5 : 5e-4;
            if (!double.IsFinite(Output + InputGradient + AdapterGradient + Weights) || Output > tolerance ||
                InputGradient > tolerance || AdapterGradient > tolerance || Weights > 2e-6)
                throw new ArithmeticException("GGML adapter or gradient diverged from dense autograd.");
        }
    }

}
