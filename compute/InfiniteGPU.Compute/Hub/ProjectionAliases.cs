namespace InfiniteGPU.Compute.Hub;

/// <summary>Bind the native spelling of a module and its flattened ComfyUI
/// name against one verified denoiser. A flattened spelling can be ambiguous,
/// since both a dot and a literal underscore are written as an underscore.</summary>
internal sealed class ProjectionAliases
{
    private static readonly string[] FlatPrefixes = ["lora_unet_", "lora_transformer_"];
    private readonly record struct Spelling(string Path, bool Flat);
    private readonly record struct Binding(string Module, Func<LowRankFactors, ProjectionMapping>? Translate);
    private readonly Dictionary<Spelling, Binding?> _aliases = [];

    internal ProjectionAliases(IReadOnlySet<string> modules, bool joined)
    {
        foreach (string name in modules)
            Register(new(name.Replace('.', '_'), true), new(name, null));

        // Two input projections alone cannot distinguish a coupled transformer
        // from one with joined multimodal attention. Require its block signature.
        bool selected = false;
        if (modules.Contains("blocks.0.attn1.to_q") && modules.Contains("blocks.0.attn2.to_k"))
        {
            Select();
            bool paired = modules.Contains("auxiliary.proj_in");
            foreach (string name in modules)
            {
                Add(WanState.OriginalProjection(name), new(name, null));
                if (paired) Add(WanState.PairedProjection(name), new(name, null));
            }
        }
        if (modules.Contains("audio_proj_in") && modules.Contains("proj_in") &&
            modules.Contains("transformer_blocks.0.attn1.to_q") &&
            modules.Contains("transformer_blocks.0.audio_attn1.to_q"))
        {
            Select();
            foreach (string name in modules) Add(LtxState.OriginalProjection(name), new(name, null));
        }
        if (modules.Contains("transformer_blocks.0.attn.add_q_proj") &&
            modules.Contains("context_embedder.token_refiner.refiner_blocks.0.attn.to_q"))
        {
            Select();
            bool glyph = modules.Contains("context_embedder_2.linear_1");
            AddExports(DualStreamState.ExportedNames(modules, glyph), pair => DualStreamState.Projection(pair, glyph));
        }
        if (modules.Contains("transformer_blocks.0.attn.to_out.0") &&
            modules.Contains("token_refiner.refiner_blocks.0.attn.to_out.0") &&
            (joined || modules.Contains("transformer_blocks.0.attn.to_q") &&
                modules.Contains("token_refiner.refiner_blocks.0.attn.to_q")))
        {
            Select();
            AddExports(PackedProjections.ExportedNames(modules), pair => PackedProjections.Map(pair, joined));
        }

        void Select()
        {
            if (selected) throw new InvalidDataException("Ambiguous video projection signatures.");
            selected = true;
        }
    }

    private void AddExports(IEnumerable<string> names, Func<LowRankFactors, ProjectionMapping> translate)
    {
        foreach (string name in names) Add(name, new(name, translate));
    }

    private void Add(string? source, Binding binding)
    {
        if (source == null) return;
        Register(new(source, false), binding);
        Register(new(source.Replace('.', '_'), true), binding);
    }

    private void Register(Spelling spelling, Binding binding)
    {
        if (!_aliases.TryAdd(spelling, binding) && _aliases[spelling] != binding) _aliases[spelling] = null;
    }

    internal ProjectionMapping Resolve(LowRankFactors source)
    {
        string? prefix = FlatPrefixes.FirstOrDefault(p => source.Name.StartsWith(p, StringComparison.Ordinal));
        var key = prefix == null ? new Spelling(source.Name, false) : new Spelling(source.Name[prefix.Length..], true);
        if (_aliases.GetValueOrDefault(key) is not { } target)
            throw new InvalidDataException("Ambiguous or missing video projection.");
        return target.Translate?.Invoke(source with { Name = target.Module }) ?? new(source.Name, [target.Module]);
    }
}
