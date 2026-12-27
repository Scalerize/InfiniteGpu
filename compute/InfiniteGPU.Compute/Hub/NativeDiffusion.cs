using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private const string HighNoise = "high_noise_model/";
    private const string LowNoise = "low_noise_model/";

    private async Task<PipelineBundle> InspectExpertDiffusionAsync(string repository, PublicRepository manifest,
        HubReadPolicy policy, CancellationToken ct)
    {
        var (high, _) = await ReadDefinitionAsync(repository, manifest, true, policy, ct);
        return await InspectNativeDiffusionAsync(repository, manifest, high, policy, ct, dual: true);
    }

    private async Task<(WanDefinition Definition, long Bytes)> ReadDefinitionAsync(string repository,
        PublicRepository manifest, bool dual, HubReadPolicy policy, CancellationToken ct)
    {
        var location = HubLocation.Parse(repository);
        long bytes = 0;
        async Task<WanDefinition> ReadAsync(string folder)
        {
            string name = folder + "config.json";
            var file = manifest.Files.FirstOrDefault(f => f.Remote == name) ??
                throw new NotSupportedException("The selected base is missing a video definition.");
            if (checked(bytes += file.Bytes) > policy.MaxMetadataBytes)
                throw new InvalidDataException("Component directories exceed the metadata limit.");
            var uri = location.Resolve(manifest.Revision, name);
            byte[] content = await ReadDescriptionAsync(uri, file, policy, ct);
            using var config = JsonDocument.Parse(content);
            return WanDefinition.TryRead(config.RootElement) ?? throw new NotSupportedException(TensorProgram.Unknown);
        }
        if (!dual) return (await ReadAsync(""), bytes);
        var high = await ReadAsync(HighNoise);
        var low = await ReadAsync(LowNoise);
        if (high != low || high.ModelType != "t2v")
            throw new NotSupportedException("The noise experts have incompatible transformer configurations.");
        return (high, bytes);
    }

    private async Task<PipelineBundle> InspectNativeDiffusionAsync(string repository, PublicRepository manifest,
        WanDefinition definition, HubReadPolicy policy, CancellationToken ct, bool dual = false)
    {
        var (files, directories) = await NativeFilesAsync(repository, manifest, dual, policy, ct);
        var bundle = new PipelineBundle(repository, manifest.Revision, manifest.Tag, DiffusionArchitecture.Wan,
            manifest.License, files);
        return await BindNativeDiffusionAsync(bundle, definition, dual, directories, policy, ct);
    }

    private async Task<(List<PipelineFile> Files, long Directories)> NativeFilesAsync(string repository,
        PublicRepository manifest, bool dual, HubReadPolicy policy, CancellationToken ct)
    {
        var files = new List<PipelineFile>();
        AddTokenizer(manifest.Files, files);
        var root = manifest.Files.Where(f => !f.Remote.Contains('/') &&
            ComponentCheckpoint.IsState(f.Remote) && IsRepositoryPath(f.Remote))
            .OrderBy(f => f.Remote, StringComparer.Ordinal).ToArray();
        long directories = manifest.Files.Where(f => (!dual ? !f.Remote.Contains('/') :
                f.Remote.StartsWith(HighNoise, StringComparison.Ordinal) || f.Remote.StartsWith(LowNoise, StringComparison.Ordinal)) &&
            (f.Remote == "config.json" || f.Remote.EndsWith("/config.json", StringComparison.Ordinal) ||
                f.Remote.EndsWith(".safetensors.index.json", StringComparison.Ordinal))).Sum(f => f.Bytes);
        if (checked(directories + files.Sum(f => f.Bytes)) >= policy.MaxMetadataBytes)
            throw new InvalidDataException("Component directories exceed the metadata limit.");
        if (!dual && root.Length == 3 && !manifest.Files.Any(f => !f.Remote.Contains('/') &&
            f.Remote.EndsWith(".safetensors.index.json", StringComparison.Ordinal)))
        {
            // Whole state dictionaries identify their own module. Their order, names
            // and whether the exporter chose SafeTensors or torch.save do not matter.
            for (int i = 0; i < root.Length; i++) files.Add(WanState.Whole.Part(root[i], i, root.Length));
        }
        else
        {
            await AddComponentAsync(repository, manifest, files, dual ? HighNoise : "", WanState.High, policy, ct);
            if (dual) await AddComponentAsync(repository, manifest, files, LowNoise, WanState.Low, policy, ct);
            var selected = files.Select(f => f.Remote).ToHashSet(StringComparer.Ordinal);
            AddCompanions(root.Where(f => !selected.Contains(f.Remote)).ToArray(), files);
        }

        return (files, directories);
    }

    private static void AddCompanions(PipelineFile[] companions, List<PipelineFile> destination)
    {
        if (companions.Length != 2)
            throw new NotSupportedException("A video model needs one text encoder and one autoencoder checkpoint.");
        for (int i = 0; i < companions.Length; ++i)
            destination.Add(WanState.Companion.Part(companions[i], i, companions.Length));
    }

    private Task<PipelineBundle> BindNativeDiffusionAsync(PipelineBundle bundle, WanDefinition definition,
        bool dual, long directories, HubReadPolicy policy, CancellationToken ct,
        IReadOnlyDictionary<string, GgufHeader>? inspected = null) =>
        BindComponentsAsync(bundle, (files, tensors) => definition.Describe(files, tensors, dual),
            directories, policy, ct, inspected);

    private async Task<PipelineBundle> BindComponentsAsync(PipelineBundle bundle,
        Func<List<PipelineFile>, WeightSlice[], JsonElement> describe, long directories,
        HubReadPolicy policy, CancellationToken ct,
        IReadOnlyDictionary<string, GgufHeader>? inspected = null,
        IReadOnlyDictionary<string, byte[]>? preloaded = null)
    {
        var files = bundle.Files.ToList();
        ValidateFiles(files, policy);
        bundle = bundle with { Files = files, RequiresComponentRuntime = true };
        long allowance = checked(policy.MaxMetadataBytes - directories - files.Where(f => !IsWeight(f)).Sum(f => f.Bytes));
        if (allowance < 1) throw new InvalidDataException("Component directories exceed the metadata limit.");
        var measured = new ComponentDirectories(inspected, preloaded);
        var tensors = await ReadHeadersAsync(bundle, policy with { MaxMetadataBytes = checked((int)allowance) },
            ct, catalog: files, components: measured);
        var index = describe(files, tensors);
        if (measured.HeaderBytes + files.Where(f => f.IsDescription).Sum(f => f.Bytes) > allowance)
            throw new InvalidDataException("Combined component metadata exceeds the configured limit.");
        ValidateFiles(files, policy);
        return await DescribeDiffusionAsync(bundle, index, policy, ct, tensors);
    }

    private async Task AddComponentAsync(string repository, PublicRepository manifest,
        List<PipelineFile> destination, string folder, ComponentCheckpoint component, HubReadPolicy policy,
        CancellationToken ct)
    {
        var source = folder.Length == 0 ? manifest : Subdirectory(manifest, folder);
        bool indexed = source.Files.Any(f => !f.Remote.Contains('/') &&
            f.Remote.EndsWith(".safetensors.index.json", StringComparison.Ordinal));
        var files = source.Files.Where(f => !f.Remote.Contains('/') && IsRepositoryPath(f.Remote) &&
            (ComponentWeight().IsMatch(f.Remote) || folder.Length > 0 && ComponentCheckpoint.IsState(f.Remote) ||
                indexed && f.Remote.EndsWith(".safetensors", StringComparison.Ordinal) ||
                f.Remote.EndsWith(".safetensors.index.json", StringComparison.Ordinal))).ToArray();
        var selected = files.Where(f => ComponentCheckpoint.IsState(f.Remote)).ToArray();
        if (selected.Length == 0) throw new NotSupportedException("The denoising transformer checkpoint is missing.");
        var id = folder.Length == 0 ? repository : repository + "/" + folder[..^1];
        var shards = !indexed && selected.Length == 1 ? selected :
            await SelectWeightsAsync(id, source with { Files = files }, selected, policy, ct);
        for (int i = 0; i < shards.Length; ++i)
        {
            var file = shards[i] with { Remote = folder + shards[i].Remote };
            destination.Add(component.Part(file, i, shards.Length));
        }
    }

    private static void AddTokenizer(IReadOnlyList<PipelineFile> source, List<PipelineFile> destination)
    {
        // A distribution may preserve the original tokenizer's nested folder. Bind
        // all of its sidecars from the same directory without relying on a repo ID.
        var groups = source.Where(f => IsRepositoryPath(f.Remote))
            .Select(f => f with { Name = f.Remote[(f.Remote.LastIndexOf('/') + 1)..] })
            .Where(f => f.Name == "tokenizer.json" || PieceMetadata(f.Name))
            .GroupBy(f => f.Remote[..^f.Name.Length], StringComparer.Ordinal)
            .Where(group => group.Any(f => f.Name == "tokenizer.json" || SentencePieceVocabulary.Names.Contains(f.Name)))
            .ToArray();
        if (groups.Length == 0) throw new NotSupportedException(TensorProgram.MissingTokenizer);
        if (groups.Length != 1) throw new NotSupportedException("Multiple tokenizer directories require an explicit selection.");
        bool compiled = groups[0].Any(f => f.Name == "tokenizer.json");
        destination.AddRange(groups[0].Where(f => !compiled || !SentencePieceVocabulary.Names.Contains(f.Name))
            .Select(f => f with { ComponentVocabulary = f.Remote != f.Name }));
    }
}
