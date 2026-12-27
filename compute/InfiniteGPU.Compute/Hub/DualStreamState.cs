using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Bind the publisher's packed rows to the same projections as a Diffusers
/// export. The final adaptive affine is stored shift first in the original checkpoint.</summary>
internal static class DualStreamState
{
    internal static readonly ComponentCheckpoint Language = ComponentCheckpoint.Language("language_model.model.");

    internal static readonly ComponentCheckpoint Transformer = new("transformer",
        new ComponentState("transformer", Parameter, Split: Split));

    internal static readonly ComponentCheckpoint GlyphTransformer = new("transformer",
        new ComponentState("transformer", key => Parameter(key, true), Split: Split));

    private static string Parameter(string name) => Parameter(name, false);

    internal static ProjectionMapping Projection(LowRankFactors source, bool glyph)
    {
        string path = Parameter(source.Name + ".weight", glyph);
        var pieces = Split(path, source.Output);
        if (pieces != null) return new(source.Name, pieces.Select(p => p.Name[..^7]).ToArray());
        // The published native output norm stores shift before scale. The
        // separately exported Diffusers linear projects scale before shift.
        return new(source.Name, [path[..^7]], Chunks: path == "norm_out.linear.weight" ? [1, 0] : null);
    }

    private static readonly Dictionary<string, string> Modules = new(StringComparer.Ordinal)
    {
        ["img_in.proj"] = "x_embedder.proj",
        ["txt_in.input_embedder"] = "context_embedder.proj_in",
        ["txt_in.t_embedder.mlp.0"] = "context_embedder.time_text_embed.timestep_embedder.linear_1",
        ["txt_in.t_embedder.mlp.2"] = "context_embedder.time_text_embed.timestep_embedder.linear_2",
        ["txt_in.c_embedder.linear_1"] = "context_embedder.time_text_embed.text_embedder.linear_1",
        ["txt_in.c_embedder.linear_2"] = "context_embedder.time_text_embed.text_embedder.linear_2",
        ["guidance_in.mlp.0"] = "time_text_embed.guidance_embedder.linear_1",
        ["guidance_in.mlp.2"] = "time_text_embed.guidance_embedder.linear_2",
        ["time_in.mlp.0"] = "time_text_embed.timestep_embedder.linear_1",
        ["time_in.mlp.2"] = "time_text_embed.timestep_embedder.linear_2",
        ["vector_in.in_layer"] = "time_text_embed.text_embedder.linear_1",
        ["vector_in.out_layer"] = "time_text_embed.text_embedder.linear_2",
        ["final_layer.linear"] = "proj_out",
        ["final_layer.adaLN_modulation.1"] = "norm_out.linear"
    };

    private static readonly Dictionary<string, string> GlyphModules = new(Modules, StringComparer.Ordinal)
    {
        ["cond_type_embedding"] = "cond_type_embed",
        ["byt5_in.layernorm"] = "context_embedder_2.norm",
        ["byt5_in.fc1"] = "context_embedder_2.linear_1",
        ["byt5_in.fc2"] = "context_embedder_2.linear_2",
        ["byt5_in.fc3"] = "context_embedder_2.linear_3",
        ["vision_in.proj.0"] = "image_embedder.norm_in",
        ["vision_in.proj.1"] = "image_embedder.linear_1",
        ["vision_in.proj.3"] = "image_embedder.linear_2",
        ["vision_in.proj.4"] = "image_embedder.norm_out",
        ["time_in.mlp.0"] = "time_embed.timestep_embedder.linear_1",
        ["time_in.mlp.2"] = "time_embed.timestep_embedder.linear_2"
    };

    private static readonly IndexedModules[] Blocks =
    [
        new("double_blocks.", "transformer_blocks.", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["img_attn_qkv"] = "attn.qkv", ["txt_attn_qkv"] = "attn.add_qkv",
            ["img_attn_q"] = "attn.to_q", ["txt_attn_q"] = "attn.add_q_proj",
            ["img_attn_k"] = "attn.to_k", ["txt_attn_k"] = "attn.add_k_proj",
            ["img_attn_v"] = "attn.to_v", ["txt_attn_v"] = "attn.add_v_proj",
            ["img_attn_q_norm"] = "attn.norm_q", ["txt_attn_q_norm"] = "attn.norm_added_q",
            ["img_attn_k_norm"] = "attn.norm_k", ["txt_attn_k_norm"] = "attn.norm_added_k",
            ["img_attn_proj"] = "attn.to_out.0", ["txt_attn_proj"] = "attn.to_add_out",
            ["img_mod.linear"] = "norm1.linear", ["txt_mod.linear"] = "norm1_context.linear",
            ["img_mlp.fc1"] = "ff.net.0.proj", ["txt_mlp.fc1"] = "ff_context.net.0.proj",
            ["img_mlp.fc2"] = "ff.net.2", ["txt_mlp.fc2"] = "ff_context.net.2"
        }),
        new("single_blocks.", "single_transformer_blocks.", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["linear1"] = "attn.qkv_mlp", ["linear2"] = "proj_out",
            ["q_norm"] = "attn.norm_q", ["k_norm"] = "attn.norm_k",
            ["modulation.linear"] = "norm.linear"
        }),
        new("txt_in.individual_token_refiner.blocks.", "context_embedder.token_refiner.refiner_blocks.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["norm1"] = "norm1", ["norm2"] = "norm2",
                ["self_attn_qkv"] = "attn.qkv", ["self_attn_proj"] = "attn.to_out.0",
                ["mlp.fc1"] = "ff.net.0.proj", ["mlp.fc2"] = "ff.net.2",
                ["adaLN_modulation.1"] = "norm_out.linear"
            })
    ];

    private static string Parameter(string name, bool glyph)
    {
        int dot = name.LastIndexOf('.');
        if (dot < 1 || name[(dot + 1)..] is not ("weight" or "bias")) throw Invalid();
        string key = name[..dot];
        if ((glyph ? GlyphModules : Modules).TryGetValue(key, out string? target)) return target + name[dot..];
        foreach (var group in Blocks)
            if (group.Translate(key) is { } member) return member + name[dot..];
        throw Invalid();
    }

    internal static IEnumerable<string> ExportedNames(IReadOnlySet<string> modules, bool glyph)
    {
        var roots = glyph ? GlyphModules : Modules;
        foreach (var (source, target) in roots.Concat(Blocks.SelectMany(group => group.At(modules))))
            if (Projections(target) is { } names ? names.All(modules.Contains) : modules.Contains(target))
                yield return source;
    }

    private static string[]? Projections(string path)
    {
        int marker = path.LastIndexOf(".attn.", StringComparison.Ordinal);
        if (marker < 0) return null;
        string projection = path[(marker + 6)..];
        if (projection is not ("qkv" or "add_qkv" or "qkv_mlp")) return null;
        string Axis(string axis) => path[..(marker + 6)] +
            (projection == "add_qkv" ? "add_" + axis + "_proj" : "to_" + axis);
        string[] qkv = [Axis("q"), Axis("k"), Axis("v")];
        return projection == "qkv_mlp" ? [.. qkv, path[..marker] + ".proj_mlp"] : qkv;
    }

    private static ProjectionRange[]? Split(string name, long rows)
    {
        int split = name.LastIndexOf('.');
        if (split < 0 || Projections(name[..split]) is not { } keys) return null;
        int parts = keys.Length == 4 ? 7 : 3;
        if (rows <= 0 || rows % parts != 0) throw Invalid();
        long width = rows / parts;
        string ParameterAt(int index) => keys[index] + name[split..];
        var qkv = ProjectionRange.Attention(3 * width, width, ParameterAt(0), ParameterAt(1), ParameterAt(2));
        return parts == 3 ? qkv : [.. qkv, new(ParameterAt(3), 3 * width, 4 * width)];
    }

    private static NotSupportedException Invalid() =>
        new("Incompatible dual-stream attention projection.");
}
