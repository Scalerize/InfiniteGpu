using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    // Use the two trained text towers from a single revision. The ByT5 vocabulary
    // starts with three control tokens and all 256 bytes. No vision tower is read
    // for the text task, where the complete image context is masked.

    private async Task<VideoLibrary> LoadGlyphLibraryAsync(string repository, PublicRepository manifest, JsonElement config,
        VideoSources parts, ResolvedComponent? origin, HubReadPolicy policy, CancellationToken ct)
    {
        if (!Enabled(config, "glyph_byT5_v2") || Integer(config, "byt5_max_length") != DualStreamVideo.GlyphLength)
            throw new NotSupportedException("Expected a text tower with glyph conditioning.");
        const string library = "hunyuanvideo-community/HunyuanVideo-1.5-Diffusers-480p_t2v";
        var selected = await ResolveComponentsAsync(repository, manifest,
            [new("encoders", "HunyuanVideo15Pipeline", [library]) { AllowCompatibleSource = true }], policy, ct);
        var source = selected.Resolved["encoders"];
        PipelineFile Local(string path)
        {
            var file = Find(manifest, path);
            return origin?.Origin(file) ?? file;
        }
        PipelineFile Find(PublicRepository owner, string path) =>
            owner.Files.SingleOrDefault(f => f.Remote == path) ?? throw new NotSupportedException("Missing " + path + ".");
        parts.Charge(Find(manifest, "config.json"));
        await parts.DescribeAsync("index", source.Origin(Find(source.Source, "model_index.json")), ct);
        if (DiffusionArchitecture.Read(parts.Descriptions["index"]) != DiffusionArchitecture.GlyphVideo)
            throw ComponentFailure(repository, manifest, selected, "Select a library with both compatible text encoders.");
        foreach (string role in new[] { "text_encoder", "text_encoder_2" })
        {
            string folder = role + "/";
            await parts.DescribeAsync(role, source.Origin(Find(source.Source, folder + "config.json")), ct);
            parts.AddWeights(role, source.Source.Files.Where(f => f.Remote.StartsWith(folder, StringComparison.Ordinal)
                && ComponentWeight().IsMatch(f.Remote.AsSpan(folder.Length))).Select(source.Origin));
        }
        var vocabulary = source.Origin(Find(source.Source, "tokenizer/tokenizer.json"));
        parts.Files.Add(vocabulary with { Name = "tokenizer.json", ComponentVocabulary = true });
        if (source.Source.Files.SingleOrDefault(f => f.Remote == LocalVocabulary.ByteConfigurationSource) is { } extra)
            parts.Files.Add(source.Origin(extra) with { Name = LocalVocabulary.ByteConfiguration, ComponentVocabulary = true });

        // Use the standard text model of the original pipeline. Distilled and
        // super-resolution checkpoints have distinct conditioning and schedules.
        const string checkpoint = "transformer/480p_t2v/";
        await parts.DescribeAsync("transformer", Local(checkpoint + "config.json"), ct);
        await parts.DescribeAsync("vae", Local("vae/config.json"), ct);
        await parts.DescribeAsync("scheduler", Local("scheduler/scheduler_config.json"), ct);
        parts.AddWeights("transformer", [Local(checkpoint + "diffusion_pytorch_model.safetensors")],
            DualStreamState.GlyphTransformer);
        parts.AddWeights("vae", [Local("vae/diffusion_pytorch_model.safetensors")],
            GlyphVideoDefinition.Autoencoder);
        return new(DiffusionArchitecture.GlyphVideo, (files, _) =>
            GlyphVideoDefinition.Describe(files, parts.Descriptions), selected.Pins, "text-to-video");
    }
}
