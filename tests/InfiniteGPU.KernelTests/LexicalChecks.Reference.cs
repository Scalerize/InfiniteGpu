using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.KernelTests;

internal static partial class LexicalChecks
{
    // Deliberately scalar and token-at-a-time. No TorchSharp, sorted reads, helper from the
    // operator or cache. Read the actual BF16 lookup bytes in independently computed order.
    private sealed class Reference(Fixture weights, PerLayerEmbedding model, int hidden, int streams, double epsilon)
    {
        private const string Prefix = Layer + "ple.";
        private const string Index = Prefix + "ple_embedding.";
        private readonly int _width = hidden * streams;

        internal (double[] Lexical, double[] Input, double[] Gates, double[] Output) Run(int[] ids, float[] raw)
        {
            var a = new double[ids.Length * _width];
            var b = new double[ids.Length * hidden];
            var g = new double[ids.Length * streams];
            var c = new double[b.Length];
            var memory = new double[ids.Length][];
            for (int t = 0; t < ids.Length; ++t)
            {
                double[] state = raw.AsSpan(t * _width, _width).ToArray().Select(x => (double)x).ToArray();
                var embedding = Embedding(ids, t);
                var keys = Normalize(Linear(embedding, Prefix + "key_proj"), Prefix + "norm_key");
                var query = Normalize(state, Prefix + "norm_query");
                var values = Linear(embedding, Prefix + "value_proj");
                var gated = new double[_width];
                for (int s = 0; s < streams; ++s)
                {
                    int start = s * hidden;
                    double score = 0;
                    for (int j = start; j < start + hidden; ++j) score += query[j] * keys[j];
                    score /= Math.Sqrt(hidden);
                    double gate = Sigmoid(Math.Sign(score) * Math.Sqrt(Math.Max(1e-6, Math.Abs(score))));
                    for (int j = 0; j < hidden; ++j) gated[start + j] = values[j] * gate;
                }
                memory[t] = Normalize(gated, Prefix + "norm_conv");
                var kernel = weights.Data[Prefix + "conv1d.weight"];
                for (int j = 0; j < _width; ++j)
                {
                    double filtered = 0;
                    for (int k = 0; k < model.Kernel; ++k)
                    {
                        int pos = t - (model.Kernel - 1 - k) * model.Order;
                        if (pos >= 0) filtered += memory[pos][j] * kernel[j * model.Kernel + k];
                    }
                    state[j] += gated[j] + filtered * Sigmoid(filtered);
                }
                state.CopyTo(a, t * _width);
                var x = Mix(state, Layer + "attn_hyper_connection.", out var injection);
                x.CopyTo(b, t * hidden);
                injection.CopyTo(g, t * streams);
                for (int j = 0; j < _width; ++j) state[j] += injection[j / hidden] * x[j % hidden];
                Mix(state, Root + "hyper_connection_mixer.", out _).CopyTo(c, t * hidden);
            }
            return (a, b, g, c);
        }

        private double[] Embedding(int[] tokens, int t)
        {
            var result = new double[model.Width];
            var lengths = weights.Indices[Index + "ngram_heads_vocab_sizes"];
            var shifts = weights.Indices[Index + "ngram_heads_offsets"];
            var multipliers = weights.Indices[Index + "layer_multipliers"];
            int boundary = Array.LastIndexOf(tokens, model.EndToken, Math.Max(0, t - 1), t);
            for (int head = 0; head < lengths.Length; ++head)
            {
                int window = 2 + head / model.HeadsPerOrder;
                long key = 0;
                for (int i = 0; i < window; ++i)
                {
                    int id = t - i <= boundary ? model.EndToken : tokens[t - i];
                    key ^= id * multipliers[i];
                }
                int row = checked((int)(shifts[head] + key % lengths[head]));
                int part = Math.DivRem(row, model.RowsPerPart, out int local);
                var table = weights.Data[Index + "ngram_embedding.shard_" + part + ".weight"];
                for (int i = 0; i < model.RowWidth; ++i)
                    result[head * model.RowWidth + i] = table[local * model.RowWidth + i];
            }
            return result;
        }

        private double[] Mix(double[] state, string prefix, out double[] injection)
        {
            var normalized = Normalize(state, prefix + "hc_norm");
            var inner = Linear(normalized, prefix + "input_mix_weight_down");
            for (int i = 0; i < inner.Length; ++i)
            {
                double x = inner[i] / streams;
                inner[i] = x * Sigmoid(x);
            }
            var factors = Linear(inner, prefix + "input_mix_weight_up");
            var mixed = new double[hidden];
            for (int i = 0; i < normalized.Length; ++i)
                mixed[i % hidden] += Sigmoid(factors[i]) * normalized[i] / streams;
            injection = weights.Data.ContainsKey(prefix + "block_inject_weight.weight")
                ? Linear(normalized, prefix + "block_inject_weight").Select(x => 2 * Sigmoid(x / streams)).ToArray()
                : [];
            return mixed;
        }

        private double[] Normalize(double[] input, string name)
        {
            var scale = weights.Data[name + ".weight"];
            var result = new double[input.Length];
            for (int start = 0; start < input.Length; start += hidden)
            {
                double sum = 0;
                for (int i = start; i < start + hidden; ++i) sum += input[i] * input[i];
                double divisor = Math.Sqrt(sum / hidden + epsilon);
                for (int i = start; i < start + hidden; ++i) result[i] = scale[i] * input[i] / divisor;
            }
            return result;
        }

        private double[] Linear(double[] x, string name)
        {
            var matrix = weights.Data[name + ".weight"];
            var result = new double[matrix.Length / x.Length];
            for (int i = 0; i < matrix.Length; ++i) result[i / x.Length] += matrix[i] * x[i % x.Length];
            return result;
        }

        private static double Sigmoid(double x) => 1 / (1 + Math.Exp(-x));
    }
}
