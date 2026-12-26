using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record ClipTower
{
    public int HiddenSize { get; init; }
    public int NumAttentionHeads { get; init; }
    public int NumHiddenLayers { get; init; }
    public int ImageSize { get; init; } = 224;
    public int PatchSize { get; init; } = 16;
    public int NumFrames { get; init; } = 1;
    public int? PadTokenId { get; init; }
    public int MaxPositionEmbeddings { get; init; } = 77;
    public string HiddenAct { get; init; } = "quick_gelu";
    public double LayerNormEps { get; init; } = 1e-5;
    public int MitNumHiddenLayers { get; init; } = 1;
    public int MitNumAttentionHeads { get; init; } = 8;
}

internal sealed record ClipConfiguration
{
    public required string ModelType { get; init; }
    public ContrastiveGeometry? Contrastive { get; init; }
    public required ClipTower VisionConfig { get; init; }
    public required ClipTower TextConfig { get; init; }
    public int PromptLayers { get; init; } = 2;
    public int PromptNumAttentionHeads { get; init; } = 8;
    public string PromptHiddenAct { get; init; } = "quick_gelu";
}

internal sealed class ClipBlocks(ModelWeights weights, int tile = int.MaxValue, CancellationToken cancellation = default)
{
    internal Tensor Patches(Tensor pixels, string root, ClipTower config, bool channelsLast = false)
    {
        using var scope = NewDisposeScope();
        string prefix = root + "embeddings.";
        var patch = weights[prefix + "patch_embedding.weight"];
        if (channelsLast) patch = patch.permute(0, 3, 1, 2).contiguous();
        var embedded = nn.functional.conv2d(pixels, patch, weights.Optional(prefix + "patch_embedding.bias"),
            [config.PatchSize, config.PatchSize]).flatten(2).transpose(1, 2);
        if (weights.Optional(prefix + "class_embedding") is { } cls)
            embedded = cat([cls.reshape(1, 1, -1).expand(embedded.size(0), 1, -1), embedded], 1);
        var positions = weights.Optional(prefix + "position_embedding.weight") ?? weights[prefix + "position_embedding"];
        embedded = embedded + positions;
        if (weights.Has(root + "pre_layernorm.weight")) embedded = weights.Norm(embedded, root + "pre_layernorm", config.LayerNormEps);
        else if (weights.Has(root + "pre_layrnorm.weight")) embedded = weights.Norm(embedded, root + "pre_layrnorm", config.LayerNormEps);
        return embedded.MoveToOuterDisposeScope();
    }

    internal Tensor Attention(Tensor x, string prefix, int heads, bool causal = false, Tensor? context = null,
        bool partial = false)
    {
        using var scope = NewDisposeScope();
        Tensor q, k, v;
        if (weights.Has(prefix + ".qkv.weight"))
        {
            var fused = weights.Linear(x, prefix + ".qkv").chunk(3, -1);
            (q, k, v) = (fused[0], fused[1], fused[2]);
        }
        else
        {
            (q, k, v) = weights.Branches(x, context ?? x, prefix + ".q_proj", prefix + ".k_proj", prefix + ".v_proj");
        }
        var attended = causal && partial ? Neural.CausalRows(q, k, v, heads, tile, cancellation)
            : causal ? Neural.Attention(q, k, v, heads, causal: true)
            : Neural.AttentionRows(q, k, v, heads, tile, cancellation);
        string output = weights.Has(prefix + ".out_proj.weight") ? ".out_proj" : context is null ? ".projection" : ".proj";
        return weights.Linear(attended, prefix + output).MoveToOuterDisposeScope();
    }

    internal Tensor LayerAttention(Tensor x, string path, ClipTower config, bool causal, bool messages, int partialHeads = 0)
    {
        using var scope = NewDisposeScope();
        int heads = config.NumAttentionHeads;
        double epsilon = config.LayerNormEps;
        long length = x.size(1);
        if (messages)
        {
            var signal = weights.Linear(x.select(1, 0), path + ".message_fc").unsqueeze(0);
            var layerInput = weights.Norm(signal, path + ".message_ln", epsilon);
            signal = signal + Attention(layerInput, path + ".message_attn", heads);
            x = cat([x, signal.transpose(0, 1)], 1);
        }
        var y = weights.Norm(x, path + ".layer_norm1", epsilon);
        var update = Attention(y, path + ".self_attn", partialHeads == 0 ? heads : partialHeads, causal,
            partial: partialHeads != 0);
        return (messages ? update.narrow(1, 0, length) : update).MoveToOuterDisposeScope();
    }

    internal Tensor LayerFeedForward(Tensor x, string path, ClipTower config)
    {
        var z = weights.Norm(x, path + ".layer_norm2", config.LayerNormEps);
        var hidden = Neural.Activate(weights.Linear(z, path + ".mlp.fc1"), config.HiddenAct);
        return weights.Linear(hidden, path + ".mlp.fc2");
    }

    internal Tensor Layer(Tensor x, string path, ClipTower config, bool causal = false, bool messages = false)
    {
        using var scope = NewDisposeScope();
        long length = x.size(1);
        var skip = x + LayerAttention(x, path, config, causal, messages);
        for (long first = 0; first < length; first += tile)
        {
            cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            var target = skip.narrow(1, first, Math.Min(tile, length - first));
            target.add_(LayerFeedForward(target, path, config));
        }
        return skip.MoveToOuterDisposeScope();
    }
}
