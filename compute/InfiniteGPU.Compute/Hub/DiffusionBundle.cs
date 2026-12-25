using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    [GeneratedRegex(@"\A(?:model|diffusion_pytorch_model|pytorch_model)(?:\.fp16)?(?:-\d{5}-of-\d{5})?\.(?:safetensors|bin)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ComponentWeight();

    private static bool IsComponent(string folder) =>
        folder is "text_encoder" or "image_encoder" or "unet" or "transformer" or "vae";

    private static string? LocalComponentName(string remote)
    {
        if (remote == "model_index.json") return remote;
        if (remote == "scheduler/scheduler_config.json") return "scheduler_config.json";
        if (remote == "feature_extractor/preprocessor_config.json") return "preprocessor_config.json";
        int slash = remote.IndexOf('/');
        if (slash < 1) return null;
        string folder = remote[..slash], name = remote[(slash + 1)..];
        if (folder == "tokenizer" && Metadata.Contains(name) && name != "config.json") return name;
        if (!IsComponent(folder) || name != "config.json" && !ComponentWeight().IsMatch(name)) return null;
        return folder + "." + name;
    }

    private static bool IsAllowed(PipelineFile file)
    {
        if (file.Bytes < 1) return false;
        if (IsGguf(file)) return file.Component == null && file.CheckpointHeader == null &&
            file.Name == GgufSource.Name(GgufVolumeName.Parse(file.Remote).Part);
        if (file.CheckpointHeader != null && !file.Name.EndsWith(".bin", StringComparison.Ordinal) &&
            !IsConverted(file.Name)) return false;
        if (IsConverted(file.Name))
            return file.Component == null && IsRepositoryPath(file.Remote) && (Flax.Matches(file) || Keras.Matches(file));
        if (file.Component is { } source)
            return file.Remote == source.File && HubRevision.ValidName(source.Repository) &&
                HubRevision.ValidCommit(source.Revision) && IsRepositoryPath(source.File) &&
                source.File.EndsWith(".safetensors", StringComparison.Ordinal) && WeightFile().IsMatch(file.Name);
        if (file.Name == "pytorch_model.bin" && IsRepositoryPath(file.Remote) &&
            (file.Remote.EndsWith(".ckpt", StringComparison.OrdinalIgnoreCase) ||
             file.Remote.EndsWith(".pt", StringComparison.OrdinalIgnoreCase) ||
             file.Remote.EndsWith(".pth", StringComparison.OrdinalIgnoreCase))) return true;
        if (file.Name == "codec.safetensors" && file.TensorPrefix == "audio_tokenizer." &&
            file.Remote == "audio_tokenizer/model.safetensors") return true;
        if (file.Remote == file.Name) return Metadata.Contains(file.Name) || WeightFile().IsMatch(file.Name)
            || file.Name == "model_index.json";
        if (file.Remote == LocalVocabulary.Compatibility + file.Name)
            return CompatibilityMetadata(file.Name) || PieceMetadata(file.Name);
        if (file.Remote.EndsWith(".safetensors", StringComparison.Ordinal) && IsRepositoryPath(file.Remote)
            && file.Name.EndsWith(".safetensors", StringComparison.Ordinal) && WeightFile().IsMatch(file.Name)) return true;
        return LocalComponentName(file.Remote) == file.Name;
    }

    private static bool IsWeight(PipelineFile file) => file.Name.EndsWith(".safetensors", StringComparison.Ordinal) ||
        file.Name.EndsWith(".bin", StringComparison.Ordinal) || IsConverted(file.Name) || IsGguf(file);

    private static bool IsIndex(PipelineFile file) =>
        file.Name is "model.safetensors.index.json" or "pytorch_model.bin.index.json";

    private static IEnumerable<PipelineFile> SelectCheckpoint(IReadOnlyCollection<PipelineFile> available)
    {
        // Prefer a complete SafeTensors checkpoint. Never mix revisions, formats or precision variants.
        foreach (string extension in new[] { ".safetensors", ".bin" })
        foreach (string precision in new[] { "", ".fp16" })
        {
            var candidates = available.Where(f => f.Name.EndsWith(extension, StringComparison.Ordinal) &&
                f.Name.Contains(".fp16", StringComparison.Ordinal) == (precision != "")).ToArray();
            if (candidates.Length == 0) continue;
            var whole = candidates.FirstOrDefault(c => !c.Name.Contains("-of-", StringComparison.Ordinal));
            if (whole != null) return [whole];
            int count = candidates.Length;
            var ordered = candidates.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < count; i++)
                if (!ordered[i].Name.EndsWith(FormattableString.Invariant($"-{i + 1:00000}-of-{count:00000}{extension}"),
                    StringComparison.Ordinal)) throw new InvalidDataException("Missing checkpoint shard.");
            return ordered;
        }
        throw new NotSupportedException("A SafeTensors or tensor-only PyTorch checkpoint is required.");
    }

    private static void ValidateFiles(List<PipelineFile> files, HubReadPolicy policy)
    {
        if (files.Count > policy.MaxFiles || !files.All(IsAllowed) ||
            files.Where(f => !IsWeight(f)).Sum(f => f.Bytes) > policy.MaxMetadataBytes ||
            files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidDataException("Invalid checkpoint file list or metadata size.");
    }

    private async Task<PipelineBundle> InspectDiffusionAsync(string repository, PublicRepository manifest,
        HubReadPolicy policy, CancellationToken ct)
    {
        using var config = JsonDocument.Parse(await ReadFileAsync(
            HubLocation.Parse(repository).Resolve(manifest.Revision, "model_index.json"),
            policy.MaxMetadataBytes, ct));
        var index = config.RootElement;
        string architecture = DiffusionArchitecture.Read(index);
        var files = new List<PipelineFile>();
        var candidates = new List<PipelineFile>();
        foreach (var item in manifest.Files)
        {
            if (LocalComponentName(item.Remote) is not { } name) continue;
            var local = item with { Name = name };
            if (IsWeight(local)) candidates.Add(local);
            else files.Add(local);
        }

        foreach (var component in DiffusionArchitecture.Components(architecture))
        {
            var group = candidates.Where(f => f.Remote.StartsWith(component + "/", StringComparison.Ordinal)).ToArray();
            if (!files.Any(f => f.Name == component + ".config.json"))
                throw new NotSupportedException($"The model is missing the {component} component description.");
            files.AddRange(SelectCheckpoint(group));
        }
        ValidateFiles(files, policy);
        var bundle = new PipelineBundle(repository, manifest.Revision, string.IsNullOrEmpty(manifest.Tag) ?
            DiffusionArchitecture.DefaultTask(architecture) : manifest.Tag, architecture, manifest.License, files);
        var bound = await DescribeAsync(bundle, index, policy, ct);
        if (architecture != DiffusionArchitecture.Video &&
            !bound.Files.Any(f => f.Name is "tokenizer.json" or "vocab.txt") &&
            !(bound.Files.Any(f => f.Name == "vocab.json") && bound.Files.Any(f => f.Name == "merges.txt")))
            throw new NotSupportedException(TensorProgram.MissingTokenizer);
        try { await ValidateDenoisingAsync(bound, policy, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new NotSupportedException(TensorProgram.Incomplete, ex);
        }
        return bound;
    }
}

public static partial class DiffusionArchitecture
{
    public const string Wan = "wan";
    public const string Stable = "stable-diffusion";
    public const string Video = "stable-video-diffusion";

    internal static string[] Components(string architecture) => architecture switch
    {
        Wan => ["text_encoder", "transformer", "vae"],
        Stable => ["text_encoder", "unet", "vae"],
        Video => ["image_encoder", "unet", "vae"],
        _ => throw new ArgumentOutOfRangeException(nameof(architecture))
    };

    public static string DefaultTask(string architecture) => architecture switch
    {
        Wan => "text-to-video", Stable => "text-to-image", Video => "image-to-video",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture))
    };
}
