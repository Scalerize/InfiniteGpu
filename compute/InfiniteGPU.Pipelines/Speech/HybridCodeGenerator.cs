using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Masked, bidirectional inference over the codebooks of one frame. Only the newly revealed heads are scored.</summary>
internal sealed class HybridCodeGenerator(ICodebookWeights weights, HybridCodeGeometry model, Random random, string prefix,
    CodebookSampling sampling, CancellationToken cancellation)
{
    internal HybridCodeGenerator(StageContext stage, HybridCodeGeometry model, Random random, string prefix = "model.")
        : this(stage.Weights, model, random, prefix, CodebookSampling.Read(stage.Model), stage.Cancellation) { }

    private readonly HybridStack _decoder = new(weights, prefix + "depth_decoder.model.", model.Depth);
    private readonly string _root = prefix + "depth_decoder.";
    private readonly int[] _passes = model.Passes();
    private readonly int[] _order = new int[model.Codebooks];
    private readonly HashSet<int> _recent = [];
    private float[]? _ranking;
    private readonly string[] _heads = Enumerable.Range(0, model.Codebooks)
        .Select(i => prefix + $"depth_decoder.depth_embeddings.{i}.").ToArray();

    internal Tensor Embed(int[] codes)
    {
        if (codes.Length != model.Codebooks) throw new InvalidDataException("Invalid codebook count.");
        var ids = new int[codes.Length];
        for (int i = 0; i < codes.Length; ++i)
        {
            if ((uint)codes[i] >= (uint)model.CodebookSize) throw new InvalidDataException("Invalid codebook index.");
            ids[i] = checked(i * model.CodebookSize + codes[i]);
        }
        using var scope = NewDisposeScope();
        return weights.Lookup(prefix + "codebook_embedding", ids, cancellation).sum(0, keepdim: true).MoveToOuterDisposeScope();
    }

    internal int[] Predict(Tensor hidden, IReadOnlyList<int[]> history)
    {
        if (hidden.ndim is < 1 or > 2 || hidden.size(-1) != model.TextWidth || hidden.numel() != model.TextWidth)
            throw new InvalidDataException("Invalid frame decoding parameters.");

        using var scope = NewDisposeScope();
        var context = weights.Project(hidden.view(1, model.TextWidth), _root + "depth_linear", cancellation)
            .view(model.Codebooks, model.Depth.Width);
        var slots = weights[_root + "mask_embedding"].expand_as(context).clone();
        var codes = new int[model.Codebooks];
        for (int i = 0; i < _order.Length; i++) _order[i] = i;
        random.Shuffle(_order);
        int start = 0;
        foreach (int count in _passes)
        {
            using var pass = NewDisposeScope();
            var states = _decoder.FinalNorm(_decoder.Transform(context + slots, new(0, model.Depth.Layers),
                0, null, cancellation, causal: false));
            foreach (int index in _order.AsSpan(start, count))
            {
                using var head = NewDisposeScope();
                string path = _heads[index];
                var row = DecoderBlock.Normalize(states.narrow(0, index, 1),
                    weights[path + "embedding_norm.weight"], model.Depth.Epsilon);
                var scores = weights.Project(row, path + "embedding", cancellation).to(ScalarType.Float32, CPU).contiguous();
                var logits = MemoryMarshal.Cast<byte, float>(scores.bytes);
                if (sampling.Penalty != 1 && sampling.Window > 0 && history.Count > 0)
                    Penalize(logits, history, index, sampling.Penalty, sampling.Window, _recent);
                if (sampling.TopK > 1 && sampling.TopK < logits.Length)
                    _ranking ??= new float[logits.Length];
                codes[index] = Select(logits, random, sampling.Temperature, sampling.TopK, _ranking);
                if (start + count < codes.Length)
                    slots.narrow(0, index, 1).copy_(weights.Lookup(path + "embedding", [codes[index]], cancellation));
            }
            start += count;
        }
        if (codes.Contains(model.Eos)) Array.Fill(codes, model.Eos);
        return codes;
    }

    internal static void Penalize(Span<float> logits, IReadOnlyList<int[]> history, int index, double penalty, int window,
        HashSet<int>? recent = null)
    {
        int first = Math.Max(0, history.Count - window);
        var seen = recent ?? [];
        seen.Clear();
        for (int i = first; i < history.Count; ++i)
        {
            var frame = history[i];
            if (index >= frame.Length || (uint)frame[index] >= (uint)logits.Length)
                throw new InvalidDataException("Invalid codebook history.");
            int token = frame[index];
            if (!seen.Add(token)) continue;
            ref float score = ref logits[token];
            score = (float)(score < 0 ? score * penalty : score / penalty);
        }
    }

    internal static int Select(Span<float> logits, Random random, double temperature, int topK, float[]? ranking = null)
    {
        int best = 0;
        for (int i = 0; i < logits.Length; ++i)
        {
            if (!float.IsFinite(logits[i])) throw new InvalidDataException("Invalid codebook logit.");
            if (logits[i] > logits[best]) best = i;
        }
        if (temperature == 0 || topK == 1) return best;
        float cutoff = float.NegativeInfinity;
        if (topK > 0 && topK < logits.Length)
        {
            Span<float> sorted = ranking == null ? logits.ToArray() : ranking.AsSpan(0, logits.Length);
            if (ranking != null) logits.CopyTo(sorted);
            sorted.Sort();
            cutoff = sorted[^topK];
        }
        double peak = logits[best], total = 0;
        for (int i = 0; i < logits.Length; ++i)
        {
            double value = logits[i] < cutoff ? 0 : Math.Exp((logits[i] - peak) / temperature);
            logits[i] = (float)value;
            total += logits[i];
        }
        double target = random.NextDouble() * total;
        for (int i = 0; i < logits.Length; ++i)
            if ((target -= logits[i]) < 0) return i;
        return best;
    }
}
