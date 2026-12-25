using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

internal static partial class ExpertChecks
{
    // Deliberately perform every expert on every token and form the mixture on the CPU.
    // The production route uses topk, counting sort and a scatter without a dense expert mask.
    private static double CompareAllExperts(DecoderConfig config, IWeights archive, int layer,
        CancellationToken ct)
    {
        using var guard = inference_mode();
        using var scope = NewDisposeScope();
        var geometry = config.Experts!;
        var job = new Workload(32, 16, ReturnToEmbedding: config.TieWordEmbeddings,
            SourceWeightBytes: config.SourceWeightBytes);
        var definition = new StageDefinition(config, job, new(layer, 1));
        using var weights = new StageWeights(archive, definition, CPU, ct);
        var route = new ExpertFeedForward(weights, geometry, layer, null, null);
        string prefix = geometry.Prefix(layer);
        double error = 0;
        foreach (int tokens in new[] { 1, 13 })
        {
            using var batch = NewDisposeScope();
            var input = randn(tokens, config.HiddenSize);
            var logits = F.linear(input, weights[prefix + "gate.weight"]).contiguous();
            var values = MemoryMarshal.Cast<byte, float>(logits.bytes).ToArray();
            var coefficients = new float[values.Length];
            for (int token = 0; token < tokens; token++)
            {
                int offset = token * geometry.Count;
                var order = Enumerable.Range(0, geometry.Count).Select(i => i + offset)
                    .OrderByDescending(i => values[i]).ToArray();
                double Prob(int i) => Math.Exp((double)values[i] - values[order[0]]);
                double sum = order.Take(geometry.Normalize ? geometry.Selected : geometry.Count).Sum(Prob);
                foreach (int i in order.Take(geometry.Selected))
                    coefficients[i] = (float)(Prob(i) / sum * geometry.Scale);
            }
            var expected = zeros_like(input);
            var gates = tensor(coefficients).view(tokens, geometry.Count);
            var inactive = new HashSet<string>();
            for (int i = 0; i < geometry.Count; i++)
            {
                using var calculation = NewDisposeScope();
                var keys = geometry.Keys(prefix, i);
                Tensor Weight(string name) => geometry.Stacked
                    ? weights[name].view(geometry.Count, -1, weights[name].size(-1)).select(0, i) : weights[name];
                var gate = Weight(keys.Gate);
                Tensor up;
                if (keys.Up == null)
                {
                    var pair = gate.chunk(2, 0);
                    (gate, up) = (pair[0], pair[1]);
                }
                else up = Weight(keys.Up);
                expected.add_(Dense(gate, up, Weight(keys.Down)) * gates.narrow(1, i, 1));
                if (tokens == 1 && coefficients[i] == 0 && !geometry.Stacked)
                    inactive.UnionWith([keys.Gate, keys.Up!, keys.Down]);
            }
            if (geometry.SharedChannels != 0)
            {
                var shared = prefix + "shared_expert.";
                var common = Dense(weights[shared + "gate_proj.weight"], weights[shared + "up_proj.weight"],
                    weights[shared + "down_proj.weight"]);
                expected.add_(common * F.linear(input, weights[prefix + "shared_expert_gate.weight"]).sigmoid());
            }
            Check(route.Forward(input, ct));
            if (inactive.Count > 0 && archive is SafeTensorArchive safe)
            {
                // Inactive files do not exist on purpose. Any attempt to open one is a test failure.
                var slices = safe.Tensors.ToDictionary(t => t.Name, t => inactive.Contains(t.Name)
                    ? t with { File = t.File + ".inactive" } : t);
                var stream = definition with { Workload = job with { StreamWeights = true } };
                using var active = new StageWeights(new Slices(slices), stream, CPU, ct);
                Check(new ExpertFeedForward(active, geometry, layer, null, null).Forward(input, ct));
            }

            Tensor Dense(Tensor gate, Tensor up, Tensor down)
            {
                var left = F.linear(input, gate);
                var hidden = geometry.Activation switch
                {
                    "silu" or "swish" => left * left.sigmoid(),
                    "gelu" => left.gelu(),
                    _ => throw new NotSupportedException("No independent reference activation.")
                };
                return F.linear(hidden * F.linear(input, up), down);
            }

            void Check(Tensor actual)
            {
                double relative = (expected - actual).abs().max().item<float>() /
                    Math.Max(expected.abs().max().item<float>(), 1e-10);
                if (!double.IsFinite(relative) || relative > 1e-5)
                    throw new ArithmeticException($"Sparse and dense routing diverged by {relative}.");
                error = Math.Max(error, relative);
            }
        }
        return error;
    }
}
