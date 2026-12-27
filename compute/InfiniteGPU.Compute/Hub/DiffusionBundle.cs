using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    [GeneratedRegex(@"\A(?:model|diffusion_pytorch_model|pytorch_model)(?:\.fp16)?(?:-\d{5}-of-\d{5})?\.(?:safetensors|bin|gguf)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ComponentWeight();

    private static bool IsComponent(string folder) =>
        folder is "text_encoder" or "text_encoder_2" or "image_encoder" or "unet" or "transformer" or "transformer_2" or "vae";

    private static bool IsVocabularyFile(string name) =>
        name is "tokenizer.json" or "vocab.txt" or "vocab.json" or "merges.txt" || PieceMetadata(name);

    private static string? LocalComponentName(string remote)
    {
        if (remote == "model_index.json") return remote;
        if (remote == "scheduler/scheduler_config.json") return "scheduler_config.json";
        if (remote == "tokenizer_2/tokenizer.json") return "tokenizer_2.json";
        if (remote == LocalVocabulary.ByteConfigurationSource) return LocalVocabulary.ByteConfiguration;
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
        if (file.IsDescription)
            return file.Name == file.Remote && file.Content != null && file.Content.Length == file.Bytes &&
                file.Bytes <= ComponentCheckpoint.MaxDescriptionBytes && file.Digest is { Length: 64 } &&
                file.Component == null && file.Checkpoint == null && file.CheckpointHeader == null;
        if (file.Component is { } origin && (!HubRevision.ValidName(origin.Repository) ||
            !HubRevision.ValidCommit(origin.Revision) || origin.File != file.Remote || !IsRepositoryPath(origin.File)))
            return false;
        if (file.Checkpoint is { } component)
            return file.TensorPrefix == null && !file.Embedded && file.Content == null &&
                IsRepositoryPath(file.Remote) && component.IsValid(file) &&
                ComponentWeight().IsMatch(file.Name.AsSpan(file.Name.IndexOf('.') + 1));
        if (file.Name == LocalVocabulary.ByteConfiguration)
            return file.Remote == LocalVocabulary.ByteConfigurationSource &&
                file.Bytes <= LocalVocabulary.ByteConfigurationLimit && file.Content == null && file.CheckpointHeader == null;
        if (file.ComponentVocabulary)
            return IsRepositoryPath(file.Remote) && file.Content == null && file.CheckpointHeader == null &&
                ((file.Remote == file.Name || file.Remote.EndsWith("/" + file.Name, StringComparison.Ordinal)) &&
                    IsVocabularyFile(file.Name) ||
                LocalVocabulary.Additional(file.Name) && file.Component != null &&
                    (file.Remote == "tokenizer.json" || file.Remote.EndsWith("/tokenizer.json", StringComparison.Ordinal)));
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
        file.Name.EndsWith(".bin", StringComparison.Ordinal) || IsConverted(file.Name) || IsGguf(file) ||
        file.Checkpoint != null && ComponentCheckpoint.Gguf(file.Name);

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
            var whole = candidates.Where(c => !c.Name.Contains("-of-", StringComparison.Ordinal)).ToArray();
            if (whole.Length > 1)
                throw new NotSupportedException("Choose a single checkpoint for the component.");
            if (whole.Length == 1) return whole;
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

    private async Task<byte[]> ReadDescriptionAsync(Uri address, PipelineFile file, HubReadPolicy policy, CancellationToken ct)
    {
        if (file.Bytes <= 0 || file.Bytes > policy.MaxMetadataBytes)
            throw new InvalidDataException("A model description exceeds the metadata limit.");
        var data = file.Content ?? await ReadFileAsync(address, checked((int)file.Bytes), ct);
        CheckDescription(file, data);
        return data;
    }

    private static void CheckDescription(PipelineFile file, byte[] data)
    {
        if (data.LongLength != file.Bytes || file.Digest != null &&
            !file.Digest.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A model description failed its integrity check.");
    }

    private async Task<PipelineBundle> InspectDiffusionAsync(string repository, PublicRepository manifest,
        HubReadPolicy policy, CancellationToken ct)
    {
        var description = manifest.Files.Single(f => f.Remote == "model_index.json");
        using var config = JsonDocument.Parse(await ReadDescriptionAsync(
            HubLocation.Parse(repository).Resolve(manifest.Revision, "model_index.json"),
            description, policy, ct), DescriptionOptions);
        var index = config.RootElement;
        if (await InspectModularVideoAsync(repository, manifest, index, description, policy, ct) is { } modular)
            return modular;
        string architecture = DiffusionArchitecture.Read(index);
        if (architecture == DiffusionArchitecture.Ltx)
            return await InspectLtxLibraryAsync(repository, manifest, index, policy, ct);
        bool dual = DiffusionArchitecture.Boundary(index) != null;
        var files = SelectDiffusionFiles(manifest, architecture, dual);
        var bundle = new PipelineBundle(repository, manifest.Revision, string.IsNullOrEmpty(manifest.Tag) ?
            DiffusionArchitecture.DefaultTask(architecture) : manifest.Tag, architecture, manifest.License, files)
            { RequiresComponentRuntime = dual || DiffusionArchitecture.JointVideo(architecture) ||
                architecture == DiffusionArchitecture.TemporalUnet };
        ValidateFiles(files, policy);
        if (architecture is DiffusionArchitecture.Wan or DiffusionArchitecture.Hunyuan or DiffusionArchitecture.GlyphVideo)
        {
            async Task<JsonElement> ReadAsync(string name)
            {
                int position = files.FindIndex(f => f.Name == name);
                var file = files[position];
                byte[] content = await ReadDescriptionAsync(Address(bundle, file), file, policy, ct);
                string digest = file.Digest ?? Convert.ToHexStringLower(SHA256.HashData(content));
                files[position] = file with { Content = content, Digest = digest };
                return JsonElement.Parse(content, DescriptionOptions);
            }
            var components = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (architecture is DiffusionArchitecture.Hunyuan or DiffusionArchitecture.GlyphVideo)
            {
                components.Add("text_encoder", await ReadAsync("text_encoder.config.json"));
                components.Add("text_encoder_2", await ReadAsync("text_encoder_2.config.json"));
            }
            else
            {
                components.Add("transformer", await ReadAsync("transformer.config.json"));
                if (dual) components.Add("transformer_2", await ReadAsync("transformer_2.config.json"));
            }
            index = NormalizeVideoIndex(architecture, index, components, dual);
            if (index.TryGetProperty("quantization_config", out _))
                bundle = bundle with { RequiresComponentRuntime = true };
        }
        return await DescribeDiffusionAsync(bundle, index, policy, ct);
    }

    private static JsonElement NormalizeVideoIndex(string architecture, JsonElement index,
        IReadOnlyDictionary<string, JsonElement> components, bool dual) => architecture switch
    {
        DiffusionArchitecture.Hunyuan or DiffusionArchitecture.GlyphVideo =>
            DualStreamDefinition.WithHeads(index, components["text_encoder"], components["text_encoder_2"]),
        DiffusionArchitecture.Wan => DiffusionArchitecture.WithProjectionStorage(index, components["transformer"],
            dual ? components["transformer_2"] : null),
        _ => index
    };

    private static List<PipelineFile> SelectDiffusionFiles(PublicRepository manifest, string architecture, bool dual)
    {
        var files = new List<PipelineFile>();
        var candidates = new List<PipelineFile>();
        foreach (var item in manifest.Files)
        {
            if (LocalComponentName(item.Remote) is not { } name) continue;
            if (name == LocalVocabulary.ByteConfiguration && architecture != DiffusionArchitecture.GlyphVideo) continue;
            if (!dual && item.Remote.StartsWith("transformer_2/", StringComparison.Ordinal)) continue;
            if (architecture is not (DiffusionArchitecture.Hunyuan or DiffusionArchitecture.GlyphVideo) && (name.StartsWith("text_encoder_2.", StringComparison.Ordinal) ||
                name == "tokenizer_2.json")) continue;
            var local = item with { Name = name };
            if (IsWeight(local)) candidates.Add(local);
            else files.Add(local);
        }

        var components = DiffusionArchitecture.Components(architecture);
        foreach (var component in dual ? components.Append("transformer_2") : components)
        {
            var group = candidates.Where(f => f.Remote.StartsWith(component + "/", StringComparison.Ordinal)).ToArray();
            if (!files.Any(f => f.Name == component + ".config.json"))
                throw new NotSupportedException($"The model is missing the {component} component description.");
            files.AddRange(SelectCheckpoint(group));
        }
        return files;
    }

    private async Task<PipelineBundle> DescribeDiffusionAsync(PipelineBundle bundle, JsonElement index,
        HubReadPolicy policy, CancellationToken ct, WeightSlice[]? tensors = null)
    {
        var bound = await DescribeAsync(bundle, index, policy, ct, tensors);
        int dictionaries = DiffusionArchitecture.VocabularyCount(bound.Architecture);
        for (int i = 2; i <= dictionaries; ++i)
        {
            string name = LocalVocabulary.JsonName(i, dictionaries);
            if (!bound.Files.Any(f => f.Name == name)) throw new NotSupportedException(TensorProgram.MissingTokenizer);
        }
        if (bound.Architecture != DiffusionArchitecture.Video && !HasVocabulary(bound.Files))
            throw new NotSupportedException(TensorProgram.MissingTokenizer);
        try
        {
            if (bound.Architecture == DiffusionArchitecture.TemporalUnet)
                bound = await ValidateTemporalUnetAsync(bound, index, policy, ct);
            if (bound.Architecture is DiffusionArchitecture.Stable or DiffusionArchitecture.Video)
                await ValidateImageScheduleAsync(bound, index, policy, ct);
            bound = await ValidateDenoisingAsync(bound, index, policy, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new NotSupportedException(TensorProgram.Incomplete, ex);
        }
        return bound;
    }
}

public static partial class DiffusionArchitecture
{
    internal static int VocabularyCount(string architecture) => architecture switch
    {
        Hunyuan => 2, Video => 0, _ => 1
    };

    public const string Wan = "wan";
    public const string CogVideo = "cogvideox";
    public const string Hunyuan = "hunyuan-video";
    public const string GlyphVideo = "hunyuan-video-15";
    public const string Sana = "sana-video";
    public const string Ltx = "ltx-video";
    public const string Packed = "minimax-h3-video";
    public const string Parallel = "pan2-video";
    public const string Stable = "stable-diffusion";
    public const string TemporalUnet = "temporal-unet";
    public const string Video = "stable-video-diffusion";

    public static bool SupportsAdapter(string architecture) =>
        architecture is Wan or Hunyuan or GlyphVideo or CogVideo or Ltx or Packed or Parallel or Sana;

    internal static string[] Components(string architecture) => architecture switch
    {
        Wan or CogVideo or Sana or Parallel or Packed => ["text_encoder", "transformer", "vae"],
        Ltx => ["text_encoder", "transformer", "vae", "connectors", "audio_vae"],
        Hunyuan or GlyphVideo => ["text_encoder", "text_encoder_2", "transformer", "vae"],
        Stable or TemporalUnet => ["text_encoder", "unet", "vae"],
        Video => ["image_encoder", "unet", "vae"],
        _ => throw new ArgumentOutOfRangeException(nameof(architecture))
    };

    internal static bool JointVideo(string architecture) =>
        architecture is CogVideo or Hunyuan or GlyphVideo or Sana or Parallel or Ltx or Packed;

    public static string DefaultTask(string architecture) => architecture switch
    {
        Wan or CogVideo or Hunyuan or GlyphVideo or Sana or Parallel or TemporalUnet or Ltx or Packed => "text-to-video",
        Stable => "text-to-image", Video => "image-to-video",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture))
    };
}
