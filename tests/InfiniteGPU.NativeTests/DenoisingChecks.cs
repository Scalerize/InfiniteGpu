using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    internal static Task RunAsync(string[] args, CancellationToken ct)
    {
        set_num_threads(1);
        if (args is ["--filters"])
        {
            long before = Tensor.TotalCount;
            CompareFilters(ct);
            if (Tensor.TotalCount != before) throw new InvalidDataException("A streamed filter retained a tensor.");
            return Task.CompletedTask;
        }
        if (args is ["--shortcut", "compact" or "dense"])
        {
            ProfileShortcut(args[1] == "compact", ct);
            return Task.CompletedTask;
        }
        if (args is ["--slabs", var sourceFolder])
        {
            CompareSlabs(sourceFolder, ct);
            return Task.CompletedTask;
        }
        if (args is ["--profile", var folder, var phase])
        {
            Profile(folder, phase, ct);
            return Task.CompletedTask;
        }
        long baseline = Tensor.TotalCount;
        ct.ThrowIfCancellationRequested();
        Gelu();
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("GELU retained a tensor.");
        Console.WriteLine("PASS tanh GELU inference, non-finite tails, immutable input, boundaries and autograd.");
        Shortcuts(ct);
        ComparePredictions(ct);
        CompareFilters(ct);
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("A video denoiser retained a tensor.");
        return args switch
        {
            [] => ComponentsAsync(ct),
            ["--plan", var snapshot, var source, var output] => ExportAsync(snapshot, source, output, false, null, ct),
            ["--plan", var snapshot, var source, var output, "--stream"] => ExportAsync(snapshot, source, output, true, null, ct),
            ["--plan", var snapshot, var source, var output, "--settings", var settings] =>
                ExportAsync(snapshot, source, output, false, settings, ct),
            _ => throw new ArgumentException("Expected denoising [--plan snapshot image-or-dash new-directory [--stream|--settings file]].")
        };
    }

    private static void Gelu()
    {
        using var scope = NewDisposeScope();
        static Tensor Dense(Tensor x) => 0.5 * x * (1 + (0.7978845608028654 * (x + 0.044715 * x.pow(3))).tanh());
        static void Equal(Tensor actual, Tensor expected)
        {
            if (!actual.shape.AsSpan().SequenceEqual(expected.shape) || actual.dtype != expected.dtype ||
                !actual.contiguous().bytes.SequenceEqual(expected.contiguous().bytes))
                throw new InvalidDataException($"Tanh GELU changed {actual.dtype}/{expected.dtype} " +
                    $"by {(actual - expected).abs().max().to_type(ScalarType.Float32).item<float>():E4}.");
        }
        var values = linspace(-12, 12, 31 * 17, dtype: ScalarType.Float32).view(31, 17).transpose(0, 1);
        foreach (var type in new[] { ScalarType.Float32, ScalarType.Float64, ScalarType.Float16, ScalarType.BFloat16 })
        {
            var data = values.to_type(type);
            var original = data.clone();
            Equal(Neural.Activate(data, "gelu_new"), Dense(data));
            Equal(data, original);
        }
        var limits = tensor(new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0f, -0f, float.Epsilon,
            float.MaxValue, float.MinValue });
        Equal(Neural.Activate(limits, "gelu_fast"), Dense(limits));
        var input = values.clone().requires_grad_(true);
        var reference = values.clone().requires_grad_(true);
        var actual = Neural.Activate(input, "gelu_pytorch_tanh");
        var expected = Dense(reference);
        Equal(actual, expected);
        var upstream = values.cos();
        actual.backward([upstream]);
        expected.backward([upstream]);
        Equal(input.grad!, reference.grad!);
    }
}
