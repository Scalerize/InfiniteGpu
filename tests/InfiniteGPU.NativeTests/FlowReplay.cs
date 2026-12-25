using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Profile a committed spatial flow stage without modifying the captured request,
/// weights, activation or expected result. The ordinary worker remains the final oracle.</summary>
internal static class FlowReplay
{
    private const double MiB = 1 << 20;

    internal static void Run(string directory, int index, string[] options)
    {
        var (work, model, request, limits, plan, spatial) = SpatialCapture.Open(directory, index);
        var config = spatial.Generator;
        int first = plan.First - spatial.Image.Blocks - 1;
        int count = plan.Count, heads = 0, project = 0;
        bool isolate = false;
        string? reference = null, export = null;
        for (int i = 0; i < options.Length; i += 2)
        {
            if (i + 1 == options.Length) throw new ArgumentException("Expected a replay option value.");
            string value = options[i + 1];
            switch (options[i])
            {
                case "--layers": count = int.Parse(value); break;
                case "--heads": heads = int.Parse(value); break;
                case "--project": project = int.Parse(value); break;
                case "--isolate": isolate = bool.Parse(value); break;
                case "--reference": reference = value; break;
                case "--activation": export = value; break;
                default: throw new ArgumentException("Unknown flow replay option.");
            }
        }
        if (plan.StreamFromBytes != 0 || plan.MatrixWorkspaceBytes != 0 ||
            first < 0 || count < 1 || count > plan.Count || first + count >= config.NumSharedBlocks ||
            heads < 0 || heads > config.NumHeads) throw new InvalidDataException("Expected complete interior flow blocks.");
        var layout = config.AttentionLayout(limits.PrefillChunkTokens);
        if (project < 0 || project > layout.ProjectionRows) throw new ArgumentOutOfRangeException(nameof(options));
        if (project != 0) layout = layout with { ProjectionRows = project };
        if (layout.HeadsPerGroup != 0 || config.QueryByTile(limits.PrefillChunkTokens))
            throw new InvalidDataException("Expected resident QKV.");
        long baseline = Tensor.TotalCount;
        set_num_threads(request.Threads);
        var archive = new SafeTensorArchive(model);
        using (var weights = new ModelWeights(archive, default))
        using (var scope = NewDisposeScope())
        using (var inference = inference_mode())
        {
            var stage = new StageContext(work, model, weights, request.Parameters, limits, default);
            using var input = new ActivationStream(stage, false);
            var frame = input.Read(2);
            input.ExpectEnd();
            var state = frame[0];
            if (!state.shape.AsSpan().SequenceEqual([1L, config.Tokens, config.HiddenSize]) ||
                frame[1].item<long>() != limits.DiffusionSeed) throw new InvalidDataException("Invalid flow state.");
            Console.WriteLine($"Stage {index}, {request.Threads} threads, {count} layers, {heads}/{config.NumHeads} heads, " +
                $"tokens {config.Tokens}, projection tile {layout.ProjectionRows}, attention tile {layout.AttentionRows}.");
            var query = empty_like(state);
            var key = heads == 0 ? empty_like(state) :
                empty([1, config.NumHeads, config.Tokens, config.HiddenSize / config.NumHeads], ScalarType.Float32);
            var value = empty_like(key);
            var watch = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            for (int i = first; i < first + count; ++i)
            {
                string path = $"{config.Prefix}shared_blocks.{i}.";
                using var component = isolate ? weights.Component(path[..^1]) : null;
                var active = component ?? weights;
                if (isolate) path = "";
                var block = new FlowTransformer(stage with { Weights = active }, config, config.Prefix);
                Measure("QKV", () => block.Project(state, query, key, value, path, config.Tokens, layout.ProjectionRows));
                Measure("Attention", () => block.Attend(state, query, key, value, path, config.Tokens, layout.AttentionRows, heads));
                Measure("MLP", () => block.FeedForward(state, path, config.Tokens, layout.ProjectionRows));
            }
            process.Refresh();
            Console.WriteLine($"Total {watch.Elapsed.TotalSeconds:F3}s, CPU {(process.TotalProcessorTime - cpu).TotalSeconds:F3}s, " +
                $"peak commit {process.PeakPagedMemorySize64 / MiB:F1} MiB vs {plan.MemoryBytes / MiB:F1} MiB.");
            if (process.PeakPagedMemorySize64 > plan.MemoryBytes) throw new InvalidDataException("Stage exceeded planned memory.");
            Console.WriteLine($"Activation payload {Convert.ToHexString(SHA256.HashData(state.bytes))}.");
            if (reference != null) Compare(state, reference, false);
            if (count == plan.Count) Compare(state, Path.Combine(work, "expected.activation"), true);
            if (export != null)
            {
                string folder = Directory.CreateDirectory(export).FullName;
                int end = checked(plan.First + count);
                var parameters = request.Parameters with { Partition = new([plan with { Count = count }]) };
                var capture = stage with { Directory = folder, Parameters = parameters };
                using (var stream = new ActivationStream(capture, true)) stream.Write(state, frame[1]);
                File.Move(capture.OutputPath, Path.Combine(folder, $"{end}.activation"));
                Console.WriteLine($"Captured boundary {end} for independent stage verification.");
            }

            void Measure(string name, Action operation)
            {
                var elapsed = watch.Elapsed;
                operation();
                process.Refresh();
                Console.WriteLine($"{name} {(watch.Elapsed - elapsed).TotalSeconds:F3}s, " +
                    $"working set {process.WorkingSet64 / MiB:F1} MiB, peak commit {process.PeakPagedMemorySize64 / MiB:F1} MiB.");
            }
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("Flow replay retained tensors.");
    }

    private static void Compare(Tensor state, string reference, bool igpa)
    {
        if (!File.Exists(reference) && !igpa)
        {
            using var target = new FileStream(reference, FileMode.CreateNew);
            target.Write(state.bytes);
            return;
        }
        using var source = File.OpenRead(reference);
        if (igpa) source.Position = 9 + 4 + 8 + 3 * sizeof(int);
        if (source.Length != source.Position + state.bytes.Length + (igpa ? 16 : 0))
            throw new InvalidDataException("Incorrect reference length.");
        ReadOnlySpan<float> values = MemoryMarshal.Cast<byte, float>(state.bytes);
        Span<float> chunk = stackalloc float[2048];
        var error = new ActivationError();
        for (int start = 0; start < values.Length; start += chunk.Length)
        {
            var expected = chunk[..Math.Min(chunk.Length, values.Length - start)];
            source.ReadExactly(MemoryMarshal.AsBytes(expected));
            error.Add(expected, values.Slice(start, expected.Length));
        }
        error.Verify(1e-4f);
    }
}
