using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private sealed record CausalPrompt(string Embedding, int Width, int Depth, int Heads, int Key, int Expansion, int Attention);

    private CausalPrompt BindCausalPrompt(bool normalizeHeads)
    {
        const string embedding = "text_encoder.embed_tokens.weight";
        const string layers = DualStreamVideo.Language;
        int heads = Number("text_attention_heads");
        int width = (int)Shape(embedding, 2)[1];
        int depth = Count(layers, ".self_attn.q_proj.weight");
        int query = (int)Shape(layers + "0.self_attn.q_proj.weight", 2)[0];
        int key = (int)Shape(layers + "0.self_attn.k_proj.weight", 2)[0];
        int expansion = (int)Shape(layers + "0.mlp.up_proj.weight", 2)[0];
        if (depth < 1 || heads < 1 || query % heads != 0 || key % (query / heads) != 0 || query % key != 0)
            throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i < depth; ++i)
        {
            string root = $"{layers}{i}.";
            Vector(root + "input_layernorm.weight", width);
            Vector(root + "post_attention_layernorm.weight", width);
            Matrix(root + "self_attn.q_proj.weight", query, width);
            Matrix(root + "self_attn.k_proj.weight", key, width);
            Matrix(root + "self_attn.v_proj.weight", key, width);
            Matrix(root + "self_attn.o_proj.weight", width, query);
            if (normalizeHeads)
            {
                Vector(root + "self_attn.q_norm.weight", query / heads);
                Vector(root + "self_attn.k_norm.weight", query / heads);
            }
            else if (Has(root + "self_attn.q_norm.weight") || Has(root + "self_attn.k_norm.weight"))
                throw new NotSupportedException("Unexpected attention head normalization.");
            Matrix(root + "mlp.gate_proj.weight", expansion, width);
            Matrix(root + "mlp.up_proj.weight", expansion, width);
            Matrix(root + "mlp.down_proj.weight", width, expansion);
        }
        return new(embedding, width, depth, heads, key, expansion, query);
    }
}
