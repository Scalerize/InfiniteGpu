using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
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
