using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Prefer a declared module path. For alternative export names use
/// the same semantic translations and split definitions as the checkpoint reader.</summary>
internal sealed class ProjectionDirectory
{
    private readonly Dictionary<string, WeightSlice> _matrices;
    private readonly Dictionary<string, ProjectionAliases> _aliases = new(StringComparer.Ordinal);

    internal ProjectionDirectory(IReadOnlyCollection<WeightSlice> tensors)
    {
        // A byte shape describes the physical stream. Bind A and B against
        // the logical projection, preserving the original row decoder.
        if (tensors.Any(t => t.Ggml.HasValue))
            tensors = tensors.Select(GgmlRows.Logical).ToArray();
        if (tensors.Any(t => CalibratedProjection.IsScale(t.Name)))
            tensors = CalibratedProjection.Logical(tensors).Values;
        _matrices = tensors.Where(t => t.Dimensions.Length == 2 &&
            (t.Name.StartsWith("transformer.", StringComparison.Ordinal) ||
             t.Name.StartsWith("transformer_2.", StringComparison.Ordinal)) &&
            !LowRankProjection.IsFactor(t.Name) && t.Name.EndsWith(".weight", StringComparison.Ordinal))
            .ToDictionary(t => t.Name[..^7], StringComparer.Ordinal);
        HasExperts = _matrices.Keys.Any(k => k.StartsWith("transformer_2.", StringComparison.Ordinal));
    }

    internal bool HasExperts { get; }

    internal readonly record struct Window(string Target, int Total, int Input, int First, int Rows, bool Reverse);

    private bool Joined(string prefix) =>
        _matrices.ContainsKey(prefix + "transformer_blocks.0.attn.qkv_proj") &&
        _matrices.ContainsKey(prefix + "token_refiner.refiner_blocks.0.attn.qkv_proj");

    // Diffusers names one projection per head type. A joined checkpoint stores
    // the same rows contiguously, and stores the feed-forward gate first.
    internal Window Destination(string prefix, string target)
    {
        bool joined = Joined(prefix);
        int part = -1;
        if (joined && (target.EndsWith(".attn.to_q", StringComparison.Ordinal) ||
            target.EndsWith(".attn.to_k", StringComparison.Ordinal) ||
            target.EndsWith(".attn.to_v", StringComparison.Ordinal)))
        {
            if (_matrices.ContainsKey(prefix + target))
                throw new InvalidDataException("Joined and separate attention projections cannot coexist.");
            part = "qkv".IndexOf(target[^1]);
            target = target[..^4] + "qkv_proj";
        }
        if (!_matrices.TryGetValue(prefix + target, out var tensor) || tensor.Dimensions is not
            [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue])
            throw new InvalidDataException("The selected projection does not exist in this video graph.");
        int total = (int)tensor.Dimensions[0];
        if (part >= 0 && total % 3 != 0) throw new InvalidDataException("Invalid joined attention matrix.");
        int rows = part < 0 ? total : total / 3;
        return new(target, total, (int)tensor.Dimensions[1], part < 0 ? 0 : rows * part, rows,
            joined && target.EndsWith(".ff.net.0.proj", StringComparison.Ordinal));
    }

    internal static string Local(string raw)
    {
        foreach (string root in new[] { "diffusion_model.", "model.diffusion_model." })
            if (raw.StartsWith(root, StringComparison.Ordinal)) return raw[root.Length..];
        return raw;
    }

    internal ProjectionMapping Resolve(string prefix, LowRankFactors pair, bool directPixels)
    {
        string name = pair.Name;
        if (directPixels)
        {
            var plan = PackedProjections.Map(pair);
            if (plan.Targets.Length != 1 || !name.StartsWith("blocks.", StringComparison.Ordinal) ||
                !name.EndsWith(".attn.out_proj", StringComparison.Ordinal) &&
                !name.EndsWith(".mlp.fc1", StringComparison.Ordinal) && !name.EndsWith(".mlp.fc2", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid direct decoder adapter target.");
            return plan;
        }
        if (_matrices.ContainsKey(prefix + name)) return new(name, [name]);
        if (!_aliases.TryGetValue(prefix, out var aliases))
        {
            var names = _matrices.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(key => key[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
            _aliases.Add(prefix, aliases = new(names, Joined(prefix)));
        }
        return aliases.Resolve(pair);
    }
}
