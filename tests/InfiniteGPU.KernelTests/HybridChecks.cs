using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

/// <summary>Hybrid layers must produce the same hidden rows for token, prefill and split-stage execution.</summary>
internal static class HybridChecks
{
    internal static void Run(CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        var model = new HybridGeometry(32, 48, 4, 2, 8, 128, "ccfcscfs", 7, 4, 1e-5,
            1_000_000, 10_000, .5, 1, true, true, false, false, 1);
        Sequence(model, ct);
        Sequence(model with { Operators = "ccsccss", Gated = false, SandwichNorm = false, Kernel = 3, ConvolutionBias = true }, ct);
        Sequence(model with { Operators = "cs", Kernel = 1, Window = 1 }, ct);
        Sequence(model with { Operators = "ssfc", Window = 31, HeadWidth = 12 }, ct);
        var vision = model with { Operators = "cfc", Gated = false, SandwichNorm = false, Kernel = 3, Axial = true, SpatialMerge = 2 };
        var layer = new HybridStack(new Weights(vision), "", vision);
        var input = randn(48, vision.Width);
        var all = new LayerRange(0, vision.Layers);
        Tensor Frame(Tensor x) => layer.Transform(x, all, 0, null, ct, false, 6, 4);
        var result = Frame(input);
        Equal(result, cat([Frame(input.narrow(0, 0, 24)), Frame(input.narrow(0, 24, 24))], 0), "independent frames");
        Equal(result, layer.Transform(input, all, 0, null, ct, false, 6, 4, chunkRows: 3), "axial and FFN tiles");
        var depth = model with { Operators = "fff", SandwichNorm = false };
        var columns = new HybridStack(new Weights(depth), "", depth);
        var rows = input.narrow(0, 0, 12);
        var complete = columns.Transform(rows, new(0, depth.Layers), 0, null, ct, causal: false);
        var causal = columns.Transform(rows, new(0, depth.Layers), 0, null, ct);
        if (allclose(complete, causal)) throw new InvalidDataException("A non-causal layer used a causal mask.");
        Console.WriteLine("PASS hybrid rolling histories, sliding and global attention, non-causal depth and independent axial frames.");
    }

    private static void Sequence(HybridGeometry model, CancellationToken ct)
    {
        if (JsonSerializer.Deserialize<HybridGeometry>(JsonSerializer.Serialize(model)) != model)
            throw new InvalidDataException("Hybrid geometry did not survive a metadata round trip.");
        var stack = new HybridStack(new Weights(model), "", model);
        var input = randn(23, model.Width);
        var original = input.clone();
        var range = new LayerRange(0, model.Layers);
        var expected = stack.Transform(input, range, 0, null, ct);
        Equal(expected, stack.TransformCausal(input, range, 5, ct), "tiled layer sweep");
        var start = stack.TransformCausal(input, new(0, 1), 3, ct);
        var copy = start.clone();
        Equal(expected, stack.TransformCausal(start, new(1, model.Layers - 1), 4, ct), "tiled stage boundary");
        if (!allclose(original, input, 0, 0) || !allclose(copy, start, 0, 0))
            throw new InvalidDataException("A tiled hybrid stage modified its input.");
        Tensor Cached(Tensor x, LayerRange layers, int[] lengths)
        {
            using var state = new HybridState(model, layers, checked((int)x.size(0)));
            using var scope = NewDisposeScope();
            var outputs = new List<Tensor>();
            foreach (int count in lengths)
            {
                int position = state.Length;
                outputs.Add(stack.Transform(x.narrow(0, position, count), layers, position, state, ct));
                if (state.Length != position + count) throw new InvalidDataException("Stale decoder position.");
            }
            return cat(outputs.ToArray(), 0).MoveToOuterDisposeScope();
        }
        Equal(expected, Cached(input, range, [1, 2, 7, 1, 3, 5, 4]), "non-uniform prefill");
        Equal(expected, Cached(input, range, Enumerable.Repeat(1, 23).ToArray()), "incremental decoding");
        var split = Cached(input, new(0, 1), [11, 12]);
        Equal(expected, Cached(split, new(1, model.Layers - 1), [3, 6, 14]), "layer cut");
        var prefix = stack.Transform(input.narrow(0, 0, 9), range, 0, null, ct);
        Equal(expected.narrow(0, 0, 9), prefix, "causality");
        if (model.Window == 1)
        {
            var isolated = stack.Transform(input.narrow(0, 8, 1), range, 0, null, ct);
            Equal(expected.narrow(0, 8, 1), isolated, "local window of one");
        }
    }

    private static void Equal(Tensor reference, Tensor test, string name)
    {
        float maximum = (reference - test).abs().max().item<float>();
        if (!float.IsFinite(maximum) || maximum > 5e-5f)
            throw new InvalidDataException($"Hybrid {name} has a peak absolute error of {maximum}.");
        Console.WriteLine($"{name} maximum absolute error {maximum:E2}");
    }

    private sealed class Weights : IGatedWeights
    {
        private readonly Dictionary<string, Tensor> _values = [];

        internal Weights(HybridGeometry model)
        {
            void Linear(string prefix, int rows, int columns, bool bias = false)
            {
                _values.Add(prefix + ".weight", randn(rows, columns).div_(Math.Sqrt(columns)));
                if (bias) _values.Add(prefix + ".bias", randn(rows));
            }
            int width = model.Width;
            for (int i = 0; i < model.Layers; ++i)
            {
                string key = $"layers.{i}.";
                foreach (string norm in new[] { "operator_norm", "ffn_norm", "post_operator_norm", "post_ffn_norm" })
                    _values.Add(key + norm + ".weight", randn(width).mul_(.05).add_(1));
                Linear(key + "feed_forward.w1", model.Expansion, width);
                Linear(key + "feed_forward.w2", width, model.Expansion);
                Linear(key + "feed_forward.w3", model.Expansion, width);
                if (model.Operators[i] == 'c')
                {
                    key += "conv.";
                    Linear(key + "in_proj", 3 * width, width, model.ConvolutionBias);
                    Linear(key + "out_proj", width, width, model.ConvolutionBias);
                    if (model.Axial) _values.Add(key + "spatial_conv.weight", randn(width, 1, model.Kernel, model.Kernel).mul_(.3));
                    else _values.Add(key + "conv.weight", randn(width, 1, model.Kernel).mul_(.3));
                    if (model.ConvolutionBias) _values.Add(key + "conv.bias", randn(width).mul_(.1));
                }
                else
                {
                    key += "self_attn.";
                    Linear(key + "q_proj", model.Heads * model.HeadWidth, width);
                    Linear(key + "k_proj", model.KeyValueHeads * model.HeadWidth, width);
                    Linear(key + "v_proj", model.KeyValueHeads * model.HeadWidth, width);
                    if (model.Gated) Linear(key + "gate_proj", model.Heads, width);
                    Linear(key + (model.Gated ? "o_proj" : "out_proj"), width, model.Heads * model.HeadWidth);
                    foreach (string role in new[] { "q", "k" })
                        _values.Add(key + role + (model.Gated ? "_norm.weight" : "_layernorm.weight"), ones(model.HeadWidth));
                }
            }
        }

        public Tensor this[string name] => _values[name];
        public Tensor Project(Tensor input, string name, CancellationToken ct) =>
            nn.functional.linear(input, _values[name + ".weight"], _values.GetValueOrDefault(name + ".bias"));
    }
}
