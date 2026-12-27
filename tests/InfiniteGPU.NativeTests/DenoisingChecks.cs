using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    internal static Task RunAsync(string[] args, CancellationToken ct)
    {
        set_num_threads(1);
        ComponentDictionaries();
        if (args is ["--native", var reference]) return NativeAsync(reference, ct);
        if (args is ["--expert-phases", var experts]) return ExpertPhasesAsync(experts, ct);
        if (args is ["--prompt-sections", var videos, var cog])
            return PromptSectionsAsync(videos, cog, ct);
        if (args is ["--guidance", var guided, var shared, var phased])
            return GuidanceAsync(guided, shared, phased, ct);
        if (args is ["--headers"]) return HeadersAsync(ct);
        if (args is ["--cog-headers", var directory]) return JointHeadersAsync(directory, ct);
        if (args is ["--cog", var joint]) return JointAsync(joint, ct);
        if (args is ["--noise"]) { NoiseTrajectories(); return Task.CompletedTask; }
        if (args is ["--temporal", var temporal]) return TemporalAsync(temporal, ct);
        if (args is ["--hunyuan", var dual]) return DualStreamAsync(dual, ct);
        if (args is ["--glyph", var glyph]) return DualStreamAsync(glyph, ct, glyph: true);
        if (args is ["--glyph-tokens", var vocabulary]) return GlyphTokensAsync(vocabulary, ct);
        if (args is ["--streams", var video]) return StreamsAsync(video, ct);
        if (args is ["--audiovisual", var audiovisual]) return AudioVideoAsync(audiovisual, ct);
        if (args is ["--parallel", var parallel]) return ParallelAsync(parallel, ct);
        if (args is ["--dependencies"]) return DependenciesAsync(null, ct);
        if (args is ["--ltx-headers", var ltxHeaders]) return LtxHeadersAsync(ltxHeaders, ct);
        if (args is ["--ltx", var ltx]) return LtxAsync(ltx, ct);
        if (args is ["--packed", var packed]) return PackedAsync(packed, ct);
        if (args is ["--video-adapters", var videoAdapters]) return VideoAdaptersAsync(videoAdapters, ct);
        if (args is ["--adapters", var adapters]) return AdaptersAsync(adapters, ct);
        if (args is ["--checkpoint-adapters", var checkpoints])
            return CheckpointAdaptersAsync(checkpoints, null, ct);
        if (args is ["--checkpoint-adapters", var sourceDirectory, var standalone])
            return CheckpointAdaptersAsync(sourceDirectory, standalone, ct);
        if (args is ["--direct-pixels", var direct]) return DirectPixelsAsync(direct, ct);
        if (args is ["--adapter-rows"]) return AdapterRowsAsync(ct);
        if (args is ["--packed", var packedRoot, "base" or "sampled" or "int8" or "six" or "nvfp4" or "nvfp4_header"
            or "gguf" or "lossless" or "separate" or "trellis"])
            return PackedAsync(packedRoot, ct, args[2]);
        if (args is ["--projection-rows"]) return ProjectionRowsAsync(ct);
        if (args is ["--packed-index", var schema]) return PackedIndexAsync(schema, ct);
        if (args is ["--dependencies", var captures]) return DependenciesAsync(captures, ct);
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
        NoiseTrajectories();
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("A solver retained a tensor.");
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
