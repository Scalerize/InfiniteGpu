using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

/// <summary>Independent dense FP64 forward pass over all positions, with no KV reuse, matrix
/// shortcuts or fused attention. Integer and floating-point row readers are tested separately.</summary>
internal sealed partial class QuantizedDecoderReference
{
    private readonly TransformerShape _model;
    private readonly IWeights _archive;
    private readonly RotaryFactors? _bands;
    private readonly Dictionary<string, TensorShape> _weights;

    private QuantizedDecoderReference(TransformerShape model, IWeights archive)
    {
        if (model.Experts != null || model.Absolute != null || model.Hybrid != null ||
            model.Gated != null || model.AttentionBias || model.FeedForwardBias || model.OutputBias ||
            model.Scaling is { Adaptive: false } || model.Residuals?.LocalScaling != null)
            throw new NotSupportedException("The independent reference expects a dense, unbiased rotary decoder.");
        _model = model;
        _archive = archive;
        _bands = model.Scaling?.Factors ?? RotaryWeights.Read(model, archive);
        _weights = WeightLayout.ForStage(model, new(0, model.Layers), false)
            .Where(s => !s.Auxiliary).ToDictionary(s => s.Packing?.LogicalName(s.Name) ?? s.Name);
    }

    internal static async Task TraceAsync(string directory, string prompt)
    {
        set_num_threads(1);
        using var tokenizer = new DecoderTokenizer(directory);
        var tokens = tokenizer.Encode(prompt);
        var weights = new SafeTensorArchive(directory);
        var config = DecoderConfig.Read(directory, archive: weights);
        var model = config.Shape;
        var reference = new QuantizedDecoderReference(model, weights);
        var intermediate = new List<double[]>();
        reference.Score(tokens, 1, intermediate);
        var whole = await Forward(tokens.Length, true);
        var split = await Forward(Math.Max(1, tokens.Length / 2), true);
        var dense = await Forward(Math.Max(1, tokens.Length / 2), false);
        for (int i = 0; i < whole.Count; i++)
        {
            double Relative(float[] actual, double[] target)
            {
                double sum = 0, error = 0;
                for (int j = 0; j < actual.Length; j++)
                {
                    double y = target[j], diff = y - actual[j];
                    sum += y * y;
                    error += diff * diff;
                }
                return Math.Sqrt(error / sum);
            }
            int different = whole[i].Zip(split[i]).Count(p => p.First != p.Second);
            if (i == 0) Console.WriteLine("Differences by position: " + string.Join(',', Enumerable.Range(0, tokens.Length)
                .Select(p => Enumerable.Range(p * model.Width, model.Width).Count(j => whole[i][j] != split[i][j]))));
            Console.WriteLine($"{i + 1} {different}/{whole[i].Length} " +
                $"FP64 relative L2: full {Relative(whole[i], intermediate[i]):E3}, split {Relative(split[i], intermediate[i]):E3}, " +
                $"resident {Relative(dense[i], intermediate[i]):E3}.");
        }

        async Task<List<float[]>> Forward(int chunk, bool stream)
        {
            var results = new List<float[]>();
            var job = new Workload(tokens.Length, chunk, SourceWeightBytes: config.SourceWeightBytes, InferenceOnly: true)
            { StreamWeights = stream };
            var session = Guid.NewGuid();
            for (int layer = 0; layer < model.Layers - 1; ++layer)
            {
                var stage = new StageDefinition(config, job, new(layer, 1));
                await using var worker = new DecoderStage(stage, weights, stage.PeakBytes);
                var output = new float[tokens.Length * model.Width];
                for (int start = 0; start < tokens.Length; start += chunk)
                {
                    int end = Math.Min(tokens.Length, start + chunk);
                    var reply = await worker.RunAsync(new(DecoderOp.Decode, session, start,
                        Tokens: layer == 0 ? tokens[start..end] : null,
                        Activations: layer == 0 ? null : results[^1][(start * model.Width)..(end * model.Width)])
                        { ExtendedContext = model.Scaling is { Adaptive: true } bands && tokens.Length > bands.OriginalContext },
                        default);
                    reply.Activations!.CopyTo(output, model.Width * start);
                }
                results.Add(output);
            }
            return results;
        }
    }

    internal static async Task CheckAsync(string directory, string prompt, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        set_num_threads(1);
        await DenseTests.WithModelAsync(directory, (config, archive, tokenizer) =>
            VerifyAsync(config, archive, tokenizer.Encode(prompt), limit));
    }

    private static async Task VerifyAsync(DecoderConfig config, IWeights archive, int[] tokens, int limit)
    {
        var reference = new QuantizedDecoderReference(config.Shape, archive);
        int chunks = Math.Max(1, tokens.Length / 2);
        int stages = Math.Min(3, config.Shape.Layers);
        long baseline = Tensor.TotalCount;
        var sequence = await DenseTests.GenerateAsync(config, archive, tokens, limit, 1, true, tokens.Length);
        int[] all = [.. tokens, .. sequence.Take(limit - 1).Select(p => p.Id)];
        var expected = config.Shape.Scaling is { Adaptive: true } bands && tokens.Length <= bands.OriginalContext &&
                all.Length > bands.OriginalContext
            ? Enumerable.Range(tokens.Length, limit).Select(n => reference.Score(all[..n], 1)[0]).ToArray()
            : reference.Score(all, limit);
        Console.WriteLine($"Dense FP64 {string.Join(',', expected.Select(p => $"{p.Id}/{p.Score:F8}"))}");
        Compare(sequence);
        foreach (var (count, streamed, chunk) in new[] { (stages, true, chunks), (stages, true, 1),
                     (1, false, tokens.Length), (stages, false, chunks) })
        {
            if (!streamed && Environment.GetEnvironmentVariable("INFINITEGPU_STREAM_REFERENCE") == "1") continue;
            Compare(await DenseTests.GenerateAsync(config, archive, tokens, limit, count, streamed, chunk));
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("A reference run retained tensors.");

        void Compare(List<PredictedToken> actual)
        {
            if (!expected.Select(p => p.Id).SequenceEqual(actual.Select(p => p.Id)))
                throw new InvalidDataException("Greedy decoding differs from the dense FP64 reference.");
            var delta = expected.Zip(actual, (a, b) => b.Score - a.Score).ToArray();
            double relative = Math.Sqrt(delta.Sum(d => d * d) / expected.Sum(t => t.Score * t.Score));
            Console.WriteLine($"FP64 differences {string.Join(',', delta.Select(d => d.ToString("E4")))}, " +
                $"relative L2={relative:E4}, max={delta.Max(Math.Abs):E4}");
            if (!(relative < 1e-4)) throw new InvalidDataException("Decoder differs from the FP64 reference.");
        }
    }

    private (int Id, double Score)[] Score(int[] ids, int count, List<double[]>? intermediate = null)
    {
        using var guard = no_grad();
        using var lifetime = NewDisposeScope();
        int n = ids.Length, d = _model.RotaryChannels;
        var residuals = _model.Residuals;
        (Tensor Cos, Tensor Sin) Rotation(double theta)
        {
            double[]? divisors = _bands is { } scales && _model.Scaling is { } rule
                ? (n > rule.OriginalContext ? scales.Long : scales.Short) : null;
            double amplitude = _model.Scaling?.AttentionScale ?? 1;
            var angles = tensor(Enumerable.Range(0, n).SelectMany(row => Enumerable.Range(0, d / 2)
                .Select(i => row / (Math.Pow(theta, i * 2.0 / d) * (divisors?[i] ?? 1)))).ToArray()).view(n, 1, d / 2);
            return (angles.cos() * amplitude, angles.sin() * amplitude);
        }
        var global = Rotation(_model.Theta);
        var local = residuals is null ? global : Rotation(residuals.LocalTheta);
        var causal = TorchSharp.torch.full(new long[] { n, n }, double.NegativeInfinity, dtype: ScalarType.Float64).triu_(1);
        var sliding = _model.SlidingWindow == 0 ? causal : causal +
            TorchSharp.torch.full_like(causal, double.NegativeInfinity).tril_(-_model.SlidingWindow);
        var x = Embedding(ids) * (residuals?.EmbeddingScale ?? 1);
        for (int i = 0; i < _model.Layers; i++)
        {
            using var block = NewDisposeScope();
            string layer = $"{_model.LayerRoot}layers.{i}.";
            var input = Norm(x, layer + "input_layernorm.weight");
            bool restricted = _model.WindowFor(i) != 0;
            var (cos, sin) = restricted ? local : global;
            var branch = _model.Delta is { } geometry && geometry.Recurrent(i)
                ? DeltaRule(input, layer + "linear_attn.", geometry)
                : Attention(input, layer + "self_attn.", cos, sin, restricted ? sliding : causal);
            var a = x + (residuals is null ? branch : Norm(branch, layer + "post_attention_layernorm.weight"));
            var ffn = Norm(a, layer + (residuals is null ? "post_attention_layernorm.weight" : "pre_feedforward_layernorm.weight"));
            var gate = Project(ffn, layer + "mlp.gate_proj.weight");
            var up = Project(ffn, layer + "mlp.up_proj.weight");
            var activated = residuals?.Activation switch
            {
                null or "silu" => gate * gate.sigmoid(),
                "gelu" => gate * 0.5 * (1 + (gate / Math.Sqrt(2)).erf()),
                "gelu_new" or "gelu_pytorch_tanh" => gate * 0.5 *
                    (1 + ((gate + gate.pow(3) * 0.044715) * Math.Sqrt(2 / Math.PI)).tanh()),
                _ => throw new NotSupportedException()
            };
            var delta = Project(up * activated, layer + "mlp.down_proj.weight");
            x.Dispose();
            x = (a + (residuals is null ? delta : Norm(delta, layer + "post_feedforward_layernorm.weight")))
                .MoveToOuterDisposeScope();
            intermediate?.Add(MemoryMarshal.Cast<byte, double>(x.contiguous().bytes).ToArray());
        }
        var final = Norm(x.narrow(0, n - count, count), _model.LayerRoot + "norm.weight");
        string name = _model.Tied ? WeightLayout.Tokens(_model) : _model.HeadName;
        var result = Enumerable.Repeat((Id: -1, Score: double.NegativeInfinity), count).ToArray();
        using var head = Matrix(name);
        if (head.Transposed) throw new NotSupportedException("Expected a row-oriented vocabulary.");
        for (int row = 0; row < head.Rows; row += 512)
        {
            using var tile = NewDisposeScope();
            var logits = final.mm(Read(head, row, Math.Min(512, head.Rows - row)).t());
            if (residuals?.FinalCap is { } cap) logits = (logits / cap).tanh() * cap;
            var (scores, indexes) = logits.max(1);
            for (int i = 0; i < count; ++i)
            {
                double score = scores[i].item<double>();
                if (!double.IsFinite(score)) throw new ArithmeticException("Invalid reference score.");
                if (score > result[i].Score) result[i] = (row + (int)indexes[i].item<long>(), score);
            }
        }
        return result;
    }

    private Tensor Attention(Tensor input, string prefix, Tensor cos, Tensor sin, Tensor mask)
    {
        int n = (int)input.size(0), d = _model.HeadWidth;
        int rotated = _model.RotaryChannels;
        var residuals = _model.Residuals;
        Tensor? outputGate = null;
        Tensor Heads(string part, int heads)
        {
            var h = Project(input, prefix + part + "_proj.weight").view(n, heads, -1);
            if (part == "q" && _model.Delta != null)
            {
                outputGate = h.narrow(2, d, d).reshape(n, heads * d);
                h = h.narrow(2, 0, d);
            }
            if (part != "v")
            {
                if (_model.QueryKeyNorm) h = Norm(h, prefix + part + "_norm.weight");
                if (_model.Storage?.AdjacentRotary == true)
                    h = h.view(n, heads, d / 2, 2).transpose(2, 3).reshape(n, heads, d);
                var first = h.narrow(2, 0, rotated / 2);
                var last = h.narrow(2, rotated / 2, rotated / 2);
                h = cat([first * cos - last * sin, last * cos + first * sin, h.narrow(2, rotated, d - rotated)], 2);
            }
            return h.transpose(0, 1).unsqueeze(1).expand(-1, _model.Heads / heads, n, d)
                .reshape(_model.Heads, n, d);
        }
        var q = Heads("q", _model.Heads);
        var k = Heads("k", _model.KeyValueHeads);
        var v = Heads("v", _model.KeyValueHeads);
        double scale = (residuals?.QueryScale ?? 1) / Math.Sqrt(d);
        var product = q.bmm(k.transpose(1, 2)) * scale;
        if (residuals?.AttentionCap is { } cap) product = (product / cap).tanh() * cap;
        var probabilities = (product + mask).softmax(-1);
        var output = probabilities.bmm(v).transpose(0, 1).reshape(n, _model.QueryWidth);
        if (outputGate is not null) output = output * outputGate.sigmoid();
        return Project(output, prefix + "o_proj.weight");
    }

    private Tensor Embedding(int[] ids)
    {
        using var rows = Matrix(WeightLayout.Tokens(_model));
        return cat(ids.Select(id => Read(rows, id, 1)).ToArray(), 0);
    }

    private Tensor Vector(string name)
    {
        var slice = _archive.Resolve(name);
        using var rows = new DenseMatrixRows(slice with { Dimensions = [1, slice.Dimensions.Single()] });
        return Read(rows, 0, 1);
    }

    private Tensor Norm(Tensor value, string name)
    {
        bool offset = _model.Residuals?.UnitOffset == true || _model.Delta is { RawParameters: true, ChannelsLast: false };
        var coefficients = Vector(name) + (offset ? 1 : 0);
        return value / (value.square().mean([-1], keepdim: true) + _model.Epsilon).sqrt() * coefficients;
    }

    private Tensor Project(Tensor x, string name)
    {
        using var scope = NewDisposeScope();
        using var rows = Matrix(name);
        // Tile only the output dimension. Each dense FP64 dot product still spans all inputs.
        if (rows.Transposed) return x.mm(Read(rows, 0, rows.Rows)).MoveToOuterDisposeScope();
        var result = empty(x.size(0), rows.Rows, ScalarType.Float64);
        int height = Math.Max(1, (4 << 20) / rows.Columns);
        for (int first = 0; first < rows.Rows; first += height)
        {
            using var tile = NewDisposeScope();
            int count = Math.Min(height, rows.Rows - first);
            result.narrow(1, first, count).copy_(x.mm(Read(rows, first, count).t()));
        }
        return result.MoveToOuterDisposeScope();
    }

    private IMatrixRows Matrix(string name)
    {
        var t = _weights[name];
        if (t.Encoding is { } encoding && _archive.Resolve(name) is { DType: "U8" } packed)
            return new GgufMatrixRows(packed, encoding);
        return t.Packing switch
        {
            { Channels: true } => new ChannelMatrixRows(t, _archive),
            not null => new BlockMatrixReader(BlockMatrix.Grouped(t, _archive)),
            _ => new DenseMatrixRows(_archive.Resolve(name))
        };
    }

    private static Tensor Read(IMatrixRows rows, int first, int count)
    {
        using var buffer = empty(count, rows.Columns, ScalarType.Float32, CPU);
        rows.ReadRows(first, count, MemoryMarshal.Cast<byte, float>(buffer.bytes), default);
        return buffer.to_type(ScalarType.Float64);
    }
}
