using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

internal static class ByteActivationChecks
{
    private static readonly float[] Levels = Enumerable.Range(0, 127).Select(index =>
        (float)(Math.ScaleB(1d, Math.Max(1, index >> 3) - 7) * ((index < 8 ? 0 : 1) + (index & 7) / 8d))).ToArray();

    internal static void Run()
    {
        long initial = Tensor.TotalCount;
        for (int i = 1; i < Levels.Length; i++)
        {
            float midpoint = (Levels[i - 1] + Levels[i]) * .5f;
            foreach (float x in new[] { MathF.BitDecrement(midpoint), midpoint, MathF.BitIncrement(midpoint), Levels[i] })
            {
                if (ByteActivations.E4M3(x) != Nearest(x) || ByteActivations.E4M3(-x) != -Nearest(x))
                    throw new ArithmeticException("Incorrect FP8 tie handling.");
            }
        }
        foreach (var calibration in new ActivationQuantization?[]
        {
            null,
            new(ActivationPrecision.Int8, 0, null), new(ActivationPrecision.E4M3, 0, null),
            new(ActivationPrecision.Int8, 0, .003f), new(ActivationPrecision.E4M3, 0, .0005f),
            new(ActivationPrecision.Int8, 5, null), new(ActivationPrecision.E4M3, 5, null)
        })
            Verify(calibration);
        if (Tensor.TotalCount != initial) throw new InvalidDataException("A calibrated projection retained tensors.");
        Console.WriteLine("PASS 7 input schemes, resident and streamed values and derivatives, all FP8 rounding boundaries.");
    }

    private static float Nearest(float x)
    {
        int selected = 0;
        for (int i = 1; i < Levels.Length; i++)
        {
            float prior = Math.Abs(x - Levels[selected]), next = Math.Abs(x - Levels[i]);
            if (next < prior || next == prior && i % 2 == 0) selected = i;
        }
        return Levels[selected];
    }

    private static void Verify(ActivationQuantization? calibration)
    {
        using var scope = NewDisposeScope();
        const int rows = 4;
        var random = new Random(1394);
        var source = new float[rows * 13];
        for (int i = 13; i < source.Length; i++) source[i] = random.NextSingle() - .5f;
        var expected = (float[])source.Clone();
        if (calibration is { } q)
        {
            int size = q.GroupSize > 0 ? q.GroupSize : 13;
            for (int row = 0; row < rows; row++)
            for (int i = 0; i < 13; i += size)
            {
                var chunk = expected.AsSpan(row * 13 + i, Math.Min(size, 13 - i));
                bool integral = q.Precision == ActivationPrecision.Int8;
                float scale = q.Scale ?? chunk.ToArray().Max(Math.Abs) / (integral ? 127.5f : 448f);
                if (scale == 0) continue;
                foreach (ref var value in chunk)
                {
                    float code = value / scale;
                    value = scale * (integral ? (float)Math.Clamp(Math.Round(code), -128, 127)
                        : MathF.CopySign(Nearest(Math.Min(448, Math.Abs(code))), code));
                }
            }
        }

        using var reader = new TestRows(calibration);
        var weight = tensor(reader.Values).reshape(reader.Rows, reader.Columns);
        var output = tensor(expected).reshape(rows, reader.Columns).mm(weight.t());
        var derivative = ones_like(output).mm(weight);
        foreach (var matrix in new[] { new FrozenMatrix(weight, calibration), new FrozenMatrix(reader, false, new()) })
        {
            var input = tensor(source).reshape(rows, reader.Columns).requires_grad_(true);
            var result = matrix.Project(input, null, default, null, null);
            if (!result.allclose(output, 1e-6, 1e-6)) throw new ArithmeticException("Incorrect byte projection.");
            result.sum().backward();
            if (input.grad is not { } grad || !grad.allclose(derivative, 1e-6, 1e-6))
                throw new ArithmeticException("Input calibration changed the projection gradient.");
            if (!MemoryMarshal.Cast<byte, float>(input.bytes).SequenceEqual(source))
                throw new ArithmeticException("Input calibration modified an adapter input.");
        }
    }

    private sealed class TestRows(ActivationQuantization? activation) : IMatrixRows
    {
        public int Rows => 7;
        public int Columns => 13;
        public ActivationQuantization? Activation => activation;
        internal float[] Values { get; } = Enumerable.Range(0, 7 * 13).Select(i => (i % 23 - 11) * .125f).ToArray();
        public void ReadRows(int first, int count, Span<float> target, CancellationToken ct) =>
            Values.AsSpan(first * Columns, count * Columns).CopyTo(target);
        public void Dispose() { }
    }
}
