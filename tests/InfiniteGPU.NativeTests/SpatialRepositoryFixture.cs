using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using SkiaSharp;
using static TorchSharp.torch;
using Entry = SpatialTensorArchive.Entry;
using Snapshot = RepositoryFixture.Snapshot;

/// <summary>A tiny composite model. The generator checkpoint carries architecture data but the
/// two additional sets of weights are resolved exclusively by the server's revision pins.</summary>
internal sealed record SpatialRepositoryFixture(string Model, Snapshot Main, Snapshot[] Components, PipelineRuntimeLimits Limits)
{
    internal HubReadPolicy Policy => new(Limits.MaxHeaderMiB << 20, Limits.MaxMetadataMiB << 20,
        Limits.MaxHubFiles, Limits.PinnedComponents);

    internal static SpatialRepositoryFixture Read(string settings, string cache, string model, string revision)
    {
        using var root = JsonDocument.Parse(File.ReadAllBytes(settings),
            new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var options = root.RootElement.GetProperty("TaskLimits").GetProperty("Pipelines");
        var limits = options.Deserialize<PipelineRuntimeLimits>(JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing pipeline settings.");
        var main = Local(HubLocation.Parse(model).Repository, revision);
        var policy = new HubReadPolicy(PinnedComponents: limits.PinnedComponents);
        var components = limits.PinnedComponents.Select(pair => pair.Value.EndsWith("/config.json", StringComparison.Ordinal)
                ? ComponentSource.ForConfiguration(policy, pair.Key) : ComponentSource.For(policy, pair.Key))
            .Select(c => Local(c.Repository, c.Revision)).Where(s => s != main && Directory.Exists(s.Directory))
            .Distinct().ToArray();
        return new(model, main, components, limits);

        Snapshot Local(string repo, string commit)
        {
            if (!HubRevision.ValidName(repo) || !HubRevision.ValidCommit(commit))
                throw new ArgumentException("Expected owner/model and full revision.");
            return new(repo, commit, Path.Combine(cache, repo.Replace('/', '_'), commit));
        }
    }

    internal static SpatialRepositoryFixture Create(DirectoryInfo work)
    {
        set_num_threads(1);
        using var inference = inference_mode();
        using var scope = NewDisposeScope();
        var main = Repository("generator", '1');
        var vision = Repository("vision", '2');
        var volume = Repository("volume", '3');
        var limits = new PipelineRuntimeLimits
        {
            PinnedComponents = new()
            {
                ["tiny_vision"] = $"{vision.Repository}@{vision.Revision}/model.safetensors",
                ["ss_dec_conv3d_4l3"] = $"{volume.Repository}@{volume.Revision}/ckpts/volume.safetensors"
            },
            DiffusionSeed = 1234567, MaxImagePixels = 16, MaxOutputMiB = 1, MaxActivationMiB = 4, PrefillChunkTokens = 5
        };
        var image = new SpatialEncoderConfiguration(4, 4, 2, 8, 4, 2, 2, [0, 2, 3]);
        var weights = SpatialImageChecks.Weights(image).Select(w => new Entry(w.Weight, w.Value.bytes.ToArray())).ToList();
        Extract(weights, vision.Directory, "model.safetensors", SpatialGeneration.Backbone);
        File.WriteAllText(Path.Combine(vision.Directory, "config.json"), """
            {"model_type":"dinov2_with_registers","hidden_size":8,"num_hidden_layers":4,
             "num_attention_heads":2,"num_register_tokens":2,"patch_size":2,"layer_norm_eps":1e-6}
            """);

        var scratch = work.CreateSubdirectory("weights").FullName;
        new FlowFixture(new(7, 5, 32, image.Tokens, 16, 2, 3, 1, 2, 1, 3, .04, 1.7, .125, true)).Write(scratch);
        weights.AddRange(ReadWeights(scratch));
        // A training-only storage between two selected ranges must never appear in a worker's download.
        weights.Add(new(new("pretrained_tokenizer.mesh_decoder.grid", "", 0, 32, "F32", [8]), new byte[32]));
        new LiToFixture().Write(scratch);
        weights.AddRange(ReadWeights(scratch));
        Extract(weights, volume.Directory, "ckpts/volume.safetensors", LiToConfiguration.Volume);
        using var config = JsonDocument.Parse("""
            {
              "num_latent":7, "latent_mean":0.04, "latent_std":1.7, "t_eps":0.125, "eval_ema":true,
              "patch_encoder_name":"tiny_vision_rgba_0_2_3", "num_cond_views":1, "cond_width_px":4, "cond_height_px":4,
              "optim_config":{"stg_mf_sampling_method":"euler","stg_mf_sampling_steps":1},
              "velocity_estimator_config":{"params":{
                "norm_type":"rmsnorm","use_rmsnorm":true,"use_swiglu":true,"num_modality_blocks":0,"num_modalities":1,
                "num_cfg_scale_tokens":0,"num_cfg_start_time_tokens":0,"num_cfg_end_time_tokens":0,
                "dim_hidden":16,"patch_size":1,"dim_cond_token":32,"num_self_heads":2,"num_shared_blocks":3,
                "num_time_start_tokens":2,"num_time_end_tokens":1,"num_time_delta_tokens":3
              }}
            }
            """);
        SpatialTensorArchive.Write(Path.Combine(main.Directory, "tiny_1step.ckpt"), weights, config.RootElement);
        using var bitmap = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(new SKColor(255, 0, 0, 128));
        bitmap.SetPixel(0, 0, new SKColor(0, 255, 0, 0));
        using var output = File.Create(Path.Combine(work.FullName, "input.image"));
        if (!bitmap.Encode(output, SKEncodedImageFormat.Png, 100)) throw new IOException("Image encoding failed.");
        return new(main.Repository, main, [vision, volume], limits);

        Snapshot Repository(string name, char hex) => new("local/" + name, new string(hex, 40), work.CreateSubdirectory(name).FullName);
    }

    private static Entry[] ReadWeights(string directory)
    {
        var archive = new SafeTensorArchive(directory);
        var bytes = File.ReadAllBytes(Path.Combine(directory, "model.safetensors"));
        return archive.Tensors.Select(t => new Entry(t, bytes.AsSpan(checked((int)t.Offset), checked((int)t.Length)).ToArray())).ToArray();
    }

    private static void Extract(List<Entry> weights, string root, string file, string prefix)
    {
        var selected = weights.Where(w => Matches(w)).ToArray();
        if (weights.RemoveAll(Matches) == 0) throw new InvalidDataException("Empty component.");
        string path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = File.Create(path);
        output.Write(HubClient.CompactHeader(selected.Select(w => w.Slice with { Name = w.Slice.Name[prefix.Length..] }).ToArray()));
        foreach (var item in selected) output.Write(item.Payload);

        bool Matches(Entry entry) => entry.Slice.Name.StartsWith(prefix, StringComparison.Ordinal);
    }
}
