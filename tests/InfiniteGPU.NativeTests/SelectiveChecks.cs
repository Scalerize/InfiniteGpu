using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static class SelectiveChecks
{
    internal static void Gradients()
    {
        foreach (var (count, segment) in new[] { (1, 1), (6, 1), (7, 3), (16, 4), (19, 19), (37, 6) })
            foreach (var dtype in new[] { ScalarType.Float32, ScalarType.Float64 })
                Verify(count, segment, dtype);
        using var scope = NewDisposeScope();
        var cancel = new FrozenMatrix.GradientStep();
        var input = ones(4, 2, requires_grad: true);
        var output = SelectiveGradient.Apply(input, input, input, input, -ones(2, 2), 2, cancel);
        cancel.Cancellation = new CancellationToken(true);
        output.sum().backward();
        if (input.grad is not null) throw new InvalidDataException("A cancelled state scan published gradients.");
        try { _ = SelectiveGradient.Apply(input, input, input, input, -ones(2, 2), 2, cancel); }
        catch (OperationCanceledException) { return; }
        throw new InvalidDataException("Selective scan did not honour cancellation.");
    }

    private static void Verify(int count, int segment, ScalarType dtype)
    {
        using var scope = NewDisposeScope();
        using var rng = new Generator(367, CPU);
        const int channels = 13, states = 5;
        Tensor Sample(int rows, int columns) => rand(rows, columns, generator: rng, dtype: dtype);
        var decay = -Sample(channels, states);
        var target = Sample(count, channels) - .5;
        Tensor[] inputs = [Sample(count, channels) - .5, Sample(count, channels),
            Sample(count, states) - .5, Sample(count, states) - .5];
        foreach (var input in inputs) input.requires_grad_(true);
        var probes = inputs.Select(t => t.detach().clone().requires_grad_(true)).ToArray();
        var actual = SelectiveGradient.Apply(probes[0], probes[1], probes[2], probes[3], decay, segment, new());
        (actual * target).sum().backward();
        var reference = Reference(inputs);
        (reference * target).sum().backward();
        double maximum = Difference(actual, reference);
        for (int i = 0; i < inputs.Length; ++i)
        {
            var expected = inputs[i].grad ?? throw new InvalidDataException($"Missing reference derivative {i}.");
            var value = probes[i].grad ?? throw new InvalidDataException($"Missing selective derivative {i}.");
            maximum = Math.Max(maximum, Difference(value, expected));
            if (count != 7 || dtype != ScalarType.Float64) continue;
            using var disabled = no_grad();
            var direction = inputs[i].cos();
            const double epsilon = 1e-5;
            double numerical = (Loss(i, direction * epsilon) - Loss(i, direction * -epsilon)) / (2 * epsilon);
            if (!(Math.Abs(numerical - (value * direction).sum().item<double>()) <= 1e-8))
                throw new InvalidDataException($"Wrong directional derivative for selective input {i}.");
        }
        if (!(maximum <= (dtype == ScalarType.Float64 ? 1e-12 : 1e-6)))
            throw new InvalidDataException($"Selective scan mismatch {maximum:E4}.");
        Console.WriteLine($"Selective scan {dtype}, {count} tokens, segment {segment}, max error {maximum:E3}.");

        double Loss(int i, Tensor difference)
        {
            var changed = inputs.ToArray();
            changed[i] += difference;
            return (Reference(changed) * target).sum().item<double>();
        }

        static double Difference(Tensor a, Tensor b) => (a - b).abs().max().to_type(ScalarType.Float64).item<double>();

        // A deliberately expanded, differentiable expression independent of the streaming implementation.
        Tensor Reference(Tensor[] xs)
        {
            using var nested = NewDisposeScope();
            var transitions = (xs[1].unsqueeze(2) * decay.unsqueeze(0)).exp();
            var increments = (xs[0] * xs[1]).unsqueeze(2) * xs[2].unsqueeze(1);
            var results = new Tensor[count];
            var vector = zeros_like(decay);
            for (int i = 0; i < count; ++i)
            {
                vector = transitions.select(0, i) * vector + increments.select(0, i);
                results[i] = (vector * xs[3].select(0, i)).sum(1);
            }
            return stack(results).MoveToOuterDisposeScope();
        }
    }
}
