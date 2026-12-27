using System.Globalization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Bind the original module names in the Wan state dictionaries to the roles
/// consumed by the existing Diffusers kernels. No tensor bytes are converted here.</summary>
internal static class WanState
{
    internal static readonly ComponentCheckpoint High = new("transformer", new ComponentState("transformer", Transformer));
    internal static readonly ComponentCheckpoint Low = new("transformer_2", new ComponentState("transformer_2", Transformer));
    internal static readonly ComponentCheckpoint Paired = new("transformer", new ComponentState("transformer", Auxiliary));
    // Both companion archives use torch.save in the original distribution. Either
    // may also be exported as SafeTensors. Their names are irrelevant to binding.
    private static readonly ComponentState TextEncoder = new("text_encoder", Text, "token_embedding.weight");
    private static readonly ComponentState Codec = new("vae", Autoencoder, "decoder.conv1.weight");
    internal static readonly ComponentCheckpoint Companion = new("auxiliary", TextEncoder, Codec);
    internal static readonly ComponentCheckpoint Whole = new("component", TextEncoder, Codec,
        new("transformer", Transformer, "patch_embedding.weight"));

    private static NotSupportedException Unknown() =>
        new("The checkpoint contains a parameter outside the declared video component schema.");

    private static string Text(string name)
    {
        if (name == "token_embedding.weight") return "shared.weight";
        if (name == "norm.weight") return "encoder.final_layer_norm.weight";
        if (name == "pos_embedding.embedding.weight") return "encoder.block.0.layer.0.SelfAttention.relative_attention_bias.weight";
        var parts = name.Split('.', 3);
        if (parts.Length != 3 || parts[0] != "blocks") throw Unknown();
        string path = parts[2] switch
        {
            "norm1.weight" => "0.layer_norm.weight",
            "norm2.weight" => "1.layer_norm.weight",
            "attn.q.weight" or "attn.k.weight" or "attn.v.weight" or "attn.o.weight" =>
                "0.SelfAttention." + parts[2][5..],
            "pos_embedding.embedding.weight" => "0.SelfAttention.relative_attention_bias.weight",
            "ffn.gate.0.weight" => "1.DenseReluDense.wi_0.weight",
            "ffn.fc1.weight" => "1.DenseReluDense.wi_1.weight",
            "ffn.fc2.weight" => "1.DenseReluDense.wo.weight",
            _ => throw Unknown()
        };
        return $"encoder.block.{Index(parts[1])}.layer.{path}";
    }

    private static string Auxiliary(string name)
    {
        if (name.StartsWith("base.", StringComparison.Ordinal)) return Transformer(name[5..]);
        if (name.StartsWith("flow_", StringComparison.Ordinal))
            return "auxiliary." + (name switch
            {
                "flow_in.weight" => "proj_in.weight", "flow_in.bias" => "proj_in.bias",
                "flow_head.head.weight" or "flow_head.head.bias" or "flow_head.modulation" or
                "flow_patch_embedding.weight" or "flow_patch_embedding.bias" => Transformer(name[5..]),
                _ => throw Unknown()
            });
        if (name.StartsWith("modality_embeddings.", StringComparison.Ordinal) &&
            name[20..] is "depth" or "densepose" or "raft" or "skeleton" or "segmentation")
            return "auxiliary.embeddings." + name[20..];
        throw Unknown();
    }

    // The same names translate a checkpoint, a dotted adapter and a flattened
    // export. Keep the table bijective so neither spelling needs a heuristic.
    private static readonly Dictionary<string, string> Modules = new(StringComparer.Ordinal)
    {
        ["patch_embedding"] = "patch_embedding",
        ["text_embedding.0"] = "condition_embedder.text_embedder.linear_1",
        ["text_embedding.2"] = "condition_embedder.text_embedder.linear_2",
        ["time_embedding.0"] = "condition_embedder.time_embedder.linear_1",
        ["time_embedding.2"] = "condition_embedder.time_embedder.linear_2",
        ["time_projection.1"] = "condition_embedder.time_proj",
        ["head.head"] = "proj_out"
    };
    private static readonly Dictionary<string, string> BlockModules = BlockNames();

    private static Dictionary<string, string> BlockNames()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ffn.0"] = "ffn.net.0.proj", ["ffn.2"] = "ffn.net.2", ["norm3"] = "norm2"
        };
        foreach (var (source, target) in new[] { ("self_attn.", "attn1."), ("cross_attn.", "attn2.") })
        {
            names.Add(source + "o", target + "to_out.0");
            foreach (string op in new[] { "q", "k", "v" }) names.Add(source + op, target + "to_" + op);
            foreach (string op in new[] { "norm_q", "norm_k" }) names.Add(source + op, target + op);
        }
        return names;
    }

    internal static string? PairedProjection(string name) => name switch
    {
        "auxiliary.proj_in" => "flow_in",
        "auxiliary.proj_out" => "flow_head.head",
        _ => OriginalProjection(name) is { } member ? "base." + member : null
    };

    internal static string? OriginalProjection(string name)
    {
        if (!name.StartsWith("blocks.", StringComparison.Ordinal))
            return Modules.FirstOrDefault(e => e.Value == name).Key;
        int split = name.IndexOf('.', "blocks.".Length);
        if (split < 0) return null;
        string local = name[(split + 1)..];
        var original = BlockModules.FirstOrDefault(e => e.Value == local).Key;
        return original == null ? null : name[..(split + 1)] + original;
    }

    private static string Transformer(string name)
    {
        if (name == "head.modulation") return "scale_shift_table";
        var parts = name.Split('.', 3);
        if (parts.Length == 3 && parts[0] == "blocks")
        {
            string root = $"blocks.{Index(parts[1])}.";
            if (parts[2] == "modulation") return root + "scale_shift_table";
            var (module, parameter) = Parameter(parts[2]);
            return root + (BlockModules.GetValueOrDefault(module) ?? throw Unknown()) + parameter;
        }
        var (layer, suffix) = Parameter(name);
        return (Modules.GetValueOrDefault(layer) ?? throw Unknown()) + suffix;
    }

    private static string Autoencoder(string name)
    {
        var (module, suffix) = Parameter(name);
        if (module == "conv1") return "quant_conv" + suffix;
        if (module == "conv2") return "post_quant_conv" + suffix;
        var path = module.Split('.', 2);
        if (path.Length != 2 || path[0] is not ("encoder" or "decoder")) throw Unknown();
        string inner = path[1] switch
        {
            "conv1" => "conv_in",
            "head.0" => "norm_out",
            "head.2" => "conv_out",
            "middle.1.norm" or "middle.1.to_qkv" or "middle.1.proj" => "mid_block.attentions.0." + path[1][9..],
            _ when path[1].StartsWith("middle.0.", StringComparison.Ordinal) => "mid_block.resnets.0." + Residual(path[1][9..]),
            _ when path[1].StartsWith("middle.2.", StringComparison.Ordinal) => "mid_block.resnets.1." + Residual(path[1][9..]),
            _ => Level(path[0] == "encoder", path[1])
        };
        return path[0] + "." + inner + suffix;
    }

    private static string Level(bool encoder, string layer)
    {
        var path = layer.Split('.', 3);
        string collection = encoder ? "downsamples" : "upsamples";
        if (path.Length != 3 || path[0] != collection) throw Unknown();
        int slot = Index(path[1]);
        var tail = path[2].Split('.', 3);
        if (tail.Length == 3 && tail[0] == collection)
        {
            // Residual-resolution VAE. The sampling operator follows that level's residual units.
            int unit = Index(tail[1]);
            string root = (encoder ? "down_blocks." : "up_blocks.") + slot + ".";
            if (Sampling(tail[2]))
            {
                if (unit != (encoder ? 2 : 3)) throw Unknown();
                return root + (encoder ? "downsampler." : "upsampler.") + tail[2];
            }
            return root + $"resnets.{unit}." + Residual(tail[2]);
        }

        // Earlier VAEs flatten all resolution levels in a single nn.Sequential.
        if (encoder)
            return $"down_blocks.{slot}." + (Sampling(path[2]) ? path[2] : Residual(path[2]));
        int level = slot / 4;
        if (slot % 4 == 3 && Sampling(path[2])) return $"up_blocks.{level}.upsamplers.0." + path[2];
        return $"up_blocks.{level}.resnets.{slot % 4}." + Residual(path[2]);
    }

    private static bool Sampling(string key) => key is "resample.1" or "time_conv";

    private static string Residual(string layer) => layer switch
    {
        "residual.0" => "norm1",
        "residual.2" => "conv1",
        "residual.3" => "norm2",
        "residual.6" => "conv2",
        "shortcut" => "conv_shortcut",
        _ => throw Unknown()
    };

    private static (string Module, string Suffix) Parameter(string name)
    {
        int split = name.LastIndexOf('.');
        if (split <= 0 || name[split..] is not (".gamma" or ".weight" or ".bias")) throw Unknown();
        return (name[..split], name[split..]);
    }

    private static int Index(string number) => int.TryParse(number, NumberStyles.None,
        CultureInfo.InvariantCulture, out int index) && number.Length == index.ToString(CultureInfo.InvariantCulture).Length
        ? index : throw Unknown();
}
