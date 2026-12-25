using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class DeltaChecks
{
    internal static void Gradients()
    {
        set_num_threads(1);
        var baseline = Tensor.TotalCount;
        foreach (var (count, segment) in new[] { (1, 1), (6, 1), (7, 3), (16, 4), (19, 19), (37, 6) })
            foreach (var precision in new[] { ScalarType.Float32, ScalarType.Float64 })
                CheckGradient(count, segment, precision);
        CheckCancellation();
        SelectiveChecks.Gradients();
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
        Console.WriteLine("PASS recurrent backward, interrupted graph and tensor disposal.");
    }

    private static void CheckGradient(int count, int segment, ScalarType dtype)
    {
        using var scope = NewDisposeScope();
        using var rng = new Generator(392, CPU);
        const int heads = 3, width = 4;
        Tensor Sample(int columns) => rand(count, heads, columns, generator: rng, dtype: dtype);
        Tensor[] inputs = [Sample(width) - .5, Sample(width) - .5, Sample(width) - .5,
            Sample(1).squeeze(2), Sample(1).squeeze(2)];
        foreach (var t in inputs) t.requires_grad_(true);
        var target = Sample(width) - .5;
        Tensor[] actual = inputs.Select(t => t.detach().clone().requires_grad_(true)).ToArray();
        var output = DeltaGradient.Update(actual[0], actual[1], actual[2], actual[3], actual[4], segment, new());
        (output * target).sum().backward();
        var reference = Reference(inputs);
        (reference * target).sum().backward();
        double maximum = Difference(output, reference);
        for (int i = 0; i < inputs.Length; ++i)
        {
            var expected = inputs[i].grad ?? throw new InvalidDataException($"Missing reference derivative {i}.");
            var value = actual[i].grad ?? throw new InvalidDataException($"Missing derivative {i}.");
            maximum = Math.Max(maximum, Difference(value, expected));
            if (count != 7 || dtype != ScalarType.Float64) continue;
            // A directional derivative checks every entry without using the autograd reference.
            using var disabled = no_grad();
            var direction = inputs[i].cos();
            const double epsilon = 1e-5;
            double plus = Loss(i, direction * epsilon), minus = Loss(i, direction * -epsilon);
            double derivative = (value * direction).sum().item<double>();
            if (!(Math.Abs(derivative - (plus - minus) / (2 * epsilon)) <= 1e-8))
                throw new InvalidDataException($"Wrong finite difference for recurrent argument {i}.");
        }
        if (!(maximum <= (dtype == ScalarType.Float64 ? 1e-12 : 1e-6)))
            throw new InvalidDataException($"Incorrect derivative ({maximum:E3}).");
        Console.WriteLine($"PASS recurrent {dtype} count={count} segment={segment} max error={maximum:E3}.");

        double Difference(Tensor a, Tensor b) => (a - b).abs().max().to_type(ScalarType.Float64).item<double>();

        double Loss(int i, Tensor offset)
        {
            var perturbed = inputs.ToArray();
            perturbed[i] += offset;
            return (Reference(perturbed) * target).sum().item<double>();
        }

        Tensor Reference(Tensor[] xs)
        {
            using var nested = NewDisposeScope();
            var state = zeros(heads, width, width, dtype, CPU);
            var results = new Tensor[count];
            for (int i = 0; i < count; ++i)
            {
                var query = xs[0].select(0, i).unsqueeze(-1);
                var key = xs[1].select(0, i).unsqueeze(-1);
                var value = xs[2].select(0, i);
                var decayed = state * xs[3].select(0, i).view(-1, 1, 1);
                var error = value - (decayed * key).sum(1);
                state = decayed + key * (error * xs[4].select(0, i).unsqueeze(1)).unsqueeze(1);
                results[i] = (state * query).sum(1);
            }
            return stack(results).MoveToOuterDisposeScope();
        }
    }

    private static void CheckCancellation()
    {
        using var scope = NewDisposeScope();
        var step = new FrozenMatrix.GradientStep();
        var q = ones(4, 1, 2, requires_grad: true);
        var rates = ones(4, 1);
        var output = DeltaGradient.Update(q, q, q, rates, rates, 2, step);
        step.Cancellation = new CancellationToken(true);
        output.sum().backward();
        if (q.grad is not null) throw new InvalidDataException("A cancelled frame published gradients.");
        try { _ = DeltaGradient.Update(q, q, q, rates, rates, 2, step); }
        catch (OperationCanceledException) { return; }
        throw new InvalidDataException("Did not honour recurrent cancellation.");
    }
}
