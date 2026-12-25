using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static partial class PatchVideoChecks
{
    // One whole attention layer can be sharded over its queries if every branch has all keys
    // and values. This probe measures both the duplicate work and the duplicate transfer.
    // Branches are timed serially on one host. No estimated critical path is an observed speedup.
    private static void Queries(string source, CancellationToken ct)
    {
        set_num_threads(1);
        using var description = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "config.json")));
        var archive = new SafeTensorArchive(source);
        var binding = TensorSchema.Bind(description.RootElement, archive.Tensors);
        var clip = binding.Network.PatchVideo ?? throw new InvalidDataException("A video patch model is required.");
        if (clip.Attention == PatchVideoAttention.Divided || clip.Tokens < 3)
            throw new NotSupportedException("This probe requires a joint attention grid.");
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-VideoQueries-");
        try
        {
            LocalCheckpoint.Materialize(archive, binding.Network, new(1, 1), source, work.FullName);
            File.WriteAllBytes(Path.Combine(work.FullName, "config.json"), binding.ResolvedConfig!);
            var config = Configuration.Read<VisionConfiguration>(work.FullName);
            var local = new SafeTensorArchive(work.FullName);
            long bytes = local.Tensors.Sum(t => t.Length);
            var limits = new PipelineRuntimeLimits();
            var job = new PipelineJob("test/queries", "", "video-feature-extraction", bytes, [], [], 1, PipelineBundle.Runtime, limits);
            using var inference = inference_mode();
            using var scope = NewDisposeScope();
            using var generator = new Generator(3921, CPU);
            var state = randn([1, clip.Tokens, clip.Width], generator: generator);
            using var model = new ModelWeights(local, ct);
            var stage = new StageContext(work.FullName, work.FullName, model, new(job, []), limits, ct);
            var layer = new VisionTransformer(stage, config);
            var reference = layer.Block(state, 0);
            string prefix = clip.Root + "encoder.layer.0.";
            Console.WriteLine($"Input {clip.Tokens}×{clip.Width}, {bytes} B in layer, random state, one CPU thread.");
            foreach (int branches in new[] { 1, 2, 3 })
            {
                var total = new double[3];
                var longest = new double[3];
                float error = 0;
                for (int pass = -1; pass < total.Length; pass++)
                for (int i = 0; i < branches; ++i)
                {
                    using var run = NewDisposeScope();
                    int first = (int)((long)clip.Tokens * i / branches);
                    int count = (int)((long)clip.Tokens * (i + 1) / branches) - first;
                    long start = Stopwatch.GetTimestamp();
                    var part = branches == 1 ? layer.Block(state, 0) : Slice(first, count);
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (pass >= 0)
                    {
                        longest[pass] = Math.Max(longest[pass], ms);
                        total[pass] += ms;
                    }
                    var difference = (part - reference.narrow(1, first, count)).abs().max().item<float>();
                    error = Math.Max(error, difference);
                }
                Require(error < 1e-4, $"Parallel query output differs by {error:E4}.");
                long extra = checked((branches - 1L) * (clip.TransferBytes(0) + 45));
                Console.WriteLine($"PASS {branches} parts, cumulative {total.Order().ElementAt(1):F2}ms, " +
                    $"longest {longest.Order().ElementAt(1):F2}ms, extra context and headers {extra} B, " +
                    $"duplicate weights {(branches - 1) * bytes} B, error {error:E4}.");
            }

            Tensor Slice(int start, int count)
            {
                using var run = NewDisposeScope();
                string attention = prefix + "attention.attention.";
                var normalized = model.Norm(state, prefix + "layernorm_before", config.LayerNormEps);
                var rows = normalized.narrow(1, start, count);
                Tensor q, k, v;
                if (model.Has(attention + "qkv.weight"))
                {
                    q = model.ProjectRows(rows, attention + "qkv", 0, clip.Width);
                    var kv = model.ProjectRows(normalized, attention + "qkv", clip.Width, clip.Width * 2).chunk(2, -1);
                    (k, v) = (kv[0], kv[1]);
                }
                else
                {
                    q = model.Linear(rows, attention + "query");
                    (k, v) = model.Pair(normalized, attention + "key", attention + "value");
                }
                if (model.Optional(attention + "q_bias") is { } queryBias) q.add_(queryBias);
                if (model.Optional(attention + "v_bias") is { } valueBias) v.add_(valueBias);
                var attended = Neural.AttentionRows(q, k, v, clip.Heads, limits.PrefillChunkTokens, ct);
                var skip = model.Linear(attended, prefix + "attention.output.dense").add_(state.narrow(1, start, count));
                for (int row = 0; row < count; row += limits.PrefillChunkTokens)
                {
                    using var group = NewDisposeScope();
                    var span = skip.narrow(1, row, Math.Min(limits.PrefillChunkTokens, count - row));
                    var after = model.Norm(span, prefix + "layernorm_after", config.LayerNormEps);
                    var hidden = Neural.Activate(model.Linear(after, prefix + "intermediate.dense"), config.HiddenAct);
                    span.add_(model.Linear(hidden, prefix + "output.dense"));
                }
                return skip.MoveToOuterDisposeScope();
            }
        }
        finally { work.Delete(true); }
    }
}
