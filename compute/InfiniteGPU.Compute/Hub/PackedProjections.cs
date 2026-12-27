using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

internal static partial class PackedProjections
{
    [GeneratedRegex(@"\A(?:(?:transformer_blocks|token_refiner\.refiner_blocks)\.[0-9]+\." +
        @"(?:attn\.to_(?:q|k|v|out\.0)|ff\.net\.(?:0\.proj|2))|transformer_blocks\.[0-9]+\.adaln_proj\.linear" +
        @"|context_embedder|norm_out\.linear)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Direct();

    internal static bool IsDirect(string name) => Direct().IsMatch(name);

    internal static string Prefix(WeightSlice[] weights, string root = "")
    {
        foreach (string prefix in new[] { "diffusion_model.", "model.diffusion_model.", "transformer." })
            if (weights.All(w => w.Name.StartsWith(root + prefix, StringComparison.Ordinal))) return prefix;
        return "";
    }

    private static string[] AttentionRows(string target)
    {
        string stem = target[..^"qkv_proj".Length] + "to_";
        return [stem + "q", stem + "k", stem + "v"];
    }

    internal static IEnumerable<string> ExportedNames(IReadOnlySet<string> modules)
    {
        foreach (var (source, target) in PackedVideoState.Candidates(modules))
        {
            if (target.EndsWith(".attn.qkv_proj", StringComparison.Ordinal))
            {
                var parts = AttentionRows(target);
                if (modules.Contains(target))
                {
                    // A joined matrix can also receive separately named Q/K/V adapters.
                    foreach (string part in parts) yield return part;
                }
                else if (!parts.All(modules.Contains)) continue;
            }
            else if (!modules.Contains(target)) continue;
            yield return source;
        }
    }

    internal static ProjectionMapping Map(LowRankFactors pair, bool joined = false)
    {
        string name = pair.Name;
        if (IsDirect(name)) return new(name, [name]);
        string target = PackedVideoState.AdapterProjection(name)
            ?? throw new InvalidDataException("The selected adapter includes an unknown transformer projection.");
        // Diffusers single-file conversion, 0fe91f0368fa636e43701120873fd4270a2e0915.
        // Combined Q/K/V blocks use contiguous rows. Native FF input stores gate first.
        if (target.EndsWith(".attn.qkv_proj", StringComparison.Ordinal))
        {
            if (pair.Output % 3 != 0) throw new InvalidDataException("Expected equally sized Q, K and V matrices.");
            return new(name, joined ? [target] : AttentionRows(target));
        }
        bool swap = name.EndsWith(".mlp.fc1", StringComparison.Ordinal);
        if (swap && pair.Output % 2 != 0) throw new InvalidDataException("Expected paired feed-forward matrices.");
        return new(name, [target], Chunks: swap ? [1, 0] : null);
    }

    // Generic program capture may target unrelated models. Only fill an outstanding
    // transform when a full packed block and the matching text refiner agree.
    internal static LowRankLayout Infer(LowRankLayout layout, WeightSlice[] weights)
    {
        if (layout.Projections != null || layout.Prefix is not ("" or "diffusion_model.")) return layout;
        string prefix = Prefix(weights);
        if (layout.Prefix.Length != 0 && prefix != layout.Prefix) return layout;
        var layers = new Dictionary<string, (int Input, int Output)>(StringComparer.Ordinal);
        var mappings = new List<ProjectionMapping>();
        try
        {
            foreach (var pair in LowRankFactors.Read(weights, prefix, layout.Scaling, layout.Alpha))
            {
                var plan = Map(pair);
                foreach (string target in plan.Targets)
                    if (!layers.TryAdd(target, (pair.Input, pair.Output / plan.Targets.Length))) return layout;
                if (plan.Targets is not [var first] || first != pair.Name) mappings.Add(plan);
            }
        }
        catch (InvalidDataException) { return layout; }

        if (!layers.TryGetValue("transformer_blocks.0.attn.to_q", out var q) ||
            !layers.TryGetValue("transformer_blocks.0.ff.net.2", out var ff) || q.Input != ff.Output ||
            !Complete("transformer_blocks.0.") || !Complete("token_refiner.refiner_blocks.0.")) return layout;
        int clock = 0;
        foreach (var (target, (input, output)) in layers)
        {
            if (target == "context_embedder")
            {
                if (output != q.Input) return layout;
            }
            else if (target == "norm_out.linear" || target.EndsWith(".adaln_proj.linear", StringComparison.Ordinal))
            {
                if (output != (target == "norm_out.linear" ? 2L : 18L) * q.Input ||
                    clock > 0 && clock != input) return layout;
                clock = input;
            }
            else
            {
                int op = target.IndexOf(".attn.", StringComparison.Ordinal);
                if (op < 0) op = target.IndexOf(".ff.", StringComparison.Ordinal);
                if (op < 0 || !Complete(target[..(op + 1)])) return layout;
            }
        }
        return layout with { Prefix = prefix, Projections = mappings.Count == 0 ? null : mappings.ToArray() };

        bool Complete(string block) => layers.GetValueOrDefault(block + "attn.to_q") == q &&
            layers.GetValueOrDefault(block + "attn.to_k") == q && layers.GetValueOrDefault(block + "attn.to_v") == q &&
            layers.GetValueOrDefault(block + "attn.to_out.0") == (q.Output, q.Input) &&
            layers.GetValueOrDefault(block + "ff.net.0.proj") == (q.Input, 2L * ff.Input) &&
            layers.GetValueOrDefault(block + "ff.net.2") == ff;
    }
}
