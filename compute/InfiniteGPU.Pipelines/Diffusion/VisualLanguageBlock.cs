using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using Approximate = TorchSharp.Modules.GELU.Approximate;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Shared joint attention with independent visual and language projections,
/// per-head RMS normalization, 3-D rotary positions and gated residual branches.</summary>
internal sealed class VisualLanguageBlock(ModelWeights weights, int heads, int headWidth, int tile,
    CancellationToken ct, SparseVideoAttention? sparse = null)
{
    private const double Epsilon = 1e-6;

    internal void Apply(Tensor image, Tensor text, Tensor activation, string root, Tensor cosine, Tensor sine)
    {
        using var scope = NewDisposeScope();
        var visual = weights.Linear(activation, root + "norm1.linear").chunk(6, -1);
        var language = (sparse == null ? weights.Linear(activation, root + "norm1_context.linear")
            : weights[root + "scale_shift_table_context"]).chunk(6, -1);
        var attended = Attention(Modulate(image, visual[0], visual[1]), Modulate(text, language[0], language[1]),
            image.size(1), root + "attn.", cosine, sine);
        Residual(image, visual, 0, "to_out.0", "ff.");
        Residual(text, language, image.size(1), "to_add_out", "ff_context.");

        void Residual(Tensor state, Tensor[] scales, long first, string projection, string feed)
        {
            using var stream = NewDisposeScope();
            var update = weights.Linear(attended.narrow(1, first, state.size(1)), root + "attn." + projection);
            state.add_(update.mul_(scales[2]));
            for (long offset = 0; offset < state.size(1); offset += tile)
            {
                ct.ThrowIfCancellationRequested();
                using var batch = NewDisposeScope();
                var part = state.narrow(1, offset, Math.Min(tile, state.size(1) - offset));
                var normalized = Modulate(part, scales[3], scales[4]);
                var hidden = weights.Linear(normalized, root + feed + "net.0.proj").gelu(Approximate.tanh);
                part.add_(weights.Linear(hidden, root + feed + "net.2").mul_(scales[5]));
            }
        }
    }

    internal static Tensor Modulate(Tensor x, Tensor shift, Tensor scale) =>
        nn.functional.layer_norm(x, [x.size(-1)], eps: Epsilon).mul_(1 + scale).add_(shift);

    internal Tensor Attention(Tensor input, Tensor? context, long patches, string root, Tensor cosine, Tensor sine)
    {
        using var scope = NewDisposeScope();
        Tensor Norm(Tensor tensor, string name) =>
            weights.Normalize(tensor.view(1, -1, heads, headWidth), root + name, true, Epsilon)
                .view(tensor.shape);
        var (q, k, v) = weights.Triple(input, root + "to_q", root + "to_k", root + "to_v");
        q = Norm(q, "norm_q");
        k = Norm(k, "norm_k");
        VideoAttention.Rotate(q.narrow(1, 0, patches), cosine, sine, heads);
        VideoAttention.Rotate(k.narrow(1, 0, patches), cosine, sine, heads);
        if (context is not null)
        {
            var (tq, tk, tv) = weights.Triple(context, root + "add_q_proj", root + "add_k_proj", root + "add_v_proj");
            q = cat([q, Norm(tq, "norm_added_q")], 1);
            k = cat([k, Norm(tk, "norm_added_k")], 1);
            v = cat([v, tv], 1);
        }
        var result = sparse == null ? VideoAttention.Apply(q, k, v, heads, tile, ct) :
            sparse.Apply(q, k, v, weights.Linear(input, root + "to_gate_compress"), heads, tile, ct);
        return result.MoveToOuterDisposeScope();
    }
}
